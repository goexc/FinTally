using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using FinTally.Domain.Engines;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.App.Controls;


public partial class MaterialPriceTrendChart
{
    internal void UpdateTooltip(
        Point cursorPos,
        DateOnly hoveredDate,
        PriceTrendSettlementPoint? hoveredSettlement,
        PriceTrendSegment? hoveredSegment,
        IReadOnlyList<(SupplierPriceTrendSeries Series, PriceTrendSegment Segment)> activeAtDate,
        IReadOnlyList<(SupplierPriceTrendSeries Series, PriceTrendSegment Segment)> voidedAtDate,
        IReadOnlyList<(SupplierPriceTrendSeries Series, PriceTrendPendingBand Band)> pendingAtDate,
        MaterialPriceTrendModel model)
    {
        if (hoveredSettlement is null && hoveredSegment is null && activeAtDate.Count == 0 && voidedAtDate.Count == 0 && pendingAtDate.Count == 0)
        {
            TooltipCard.Visibility = Visibility.Collapsed;
            return;
        }

        TooltipContentPanel.Children.Clear();

        // 顶部日期标题行
        var headerDock = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        var dateText = new TextBlock
        {
            Text = hoveredSettlement is not null
                ? $"{hoveredSettlement.DocDate:yyyy-MM-dd}  ·  实际结算单据"
                : $"{hoveredDate:yyyy-MM-dd}  ·  价格截面",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = CreateBrush("#0F172A")
        };
        headerDock.Children.Add(dateText);

        var unitBadge = new TextBlock
        {
            Text = model.UnitLabel,
            FontSize = 10.5,
            Foreground = CreateBrush("#64748B"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(unitBadge, Dock.Right);
        headerDock.Children.Insert(0, unitBadge);
        TooltipContentPanel.Children.Add(headerDock);

        // 若悬停命中实际结算散点，置顶展示精致单据明细卡
        if (hoveredSettlement is not null)
        {
            int colorIdx = model.Series.FirstOrDefault(s => s.SupplierId == hoveredSettlement.SupplierId)?.ColorIndex ?? 0;
            Border scatterBox = BuildSettlementTooltipBlock(hoveredSettlement, colorIdx, model.Metric);
            TooltipContentPanel.Children.Add(scatterBox);
        }

        // 当日生效的各供应商报价清单（按单价升序，最低价靠前）
        if (activeAtDate.Count > 0)
        {
            if (hoveredSettlement is not null)
            {
                TooltipContentPanel.Children.Add(new TextBlock
                {
                    Text = "同日规则基准价对比",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = CreateBrush("#64748B"),
                    Margin = new Thickness(0, 6, 0, 3)
                });
            }

            foreach ((SupplierPriceTrendSeries series, PriceTrendSegment seg) in activeAtDate.OrderBy(x => x.Segment.PlotPrice))
            {
                bool isFocused = hoveredSegment is not null && hoveredSegment.RuleId == seg.RuleId;
                TooltipContentPanel.Children.Add(BuildSegmentTooltipRow(series.ColorIndex, seg, isFocused, isVoided: false));
            }
        }

        // 若悬停命中作废规则或当日存在已作废规则
        if (voidedAtDate.Count > 0)
        {
            TooltipContentPanel.Children.Add(new TextBlock
            {
                Text = "已作废历史报价",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = CreateBrush("#9CA3AF"),
                Margin = new Thickness(0, 5, 0, 2)
            });

            foreach ((SupplierPriceTrendSeries series, PriceTrendSegment seg) in voidedAtDate.Take(3))
            {
                bool isFocused = hoveredSegment is not null && hoveredSegment.RuleId == seg.RuleId;
                TooltipContentPanel.Children.Add(BuildSegmentTooltipRow(series.ColorIndex, seg, isFocused, isVoided: true));
            }
        }

        // 待批价格区间提示
        if (pendingAtDate.Count > 0)
        {
            foreach ((SupplierPriceTrendSeries _, PriceTrendPendingBand band) in pendingAtDate.Take(3))
            {
                string endStr = band.IsOpenEnded ? "长期有效" : $"{band.EffectiveTo:yyyy-MM-dd}";
                var pendingBorder = new Border
                {
                    Background = CreateBrush("#FFFBEB"),
                    BorderBrush = CreateBrush("#FDE68A"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 3, 6, 3),
                    Margin = new Thickness(0, 4, 0, 0)
                };
                pendingBorder.Child = new TextBlock
                {
                    Text = $"[待批价] {band.SupplierName}  ({band.EffectiveFrom:yyyy-MM-dd} ~ {endStr}，规则#{band.RuleId})",
                    FontSize = 11,
                    Foreground = CreateBrush("#92400E"),
                    TextWrapping = TextWrapping.Wrap
                };
                TooltipContentPanel.Children.Add(pendingBorder);
            }
        }

        TooltipCard.Visibility = Visibility.Visible;
        TooltipCard.Measure(new Size(420, double.PositiveInfinity));
        Size cardSize = TooltipCard.DesiredSize;

        double canvasW = OverlayCanvas.ActualWidth;
        double canvasH = OverlayCanvas.ActualHeight;
        double left = cursorPos.X + 16;
        if (left + cardSize.Width > canvasW - 8)
        {
            left = cursorPos.X - cardSize.Width - 16;
        }
        left = Math.Max(8, Math.Min(left, Math.Max(8, canvasW - cardSize.Width - 8)));

        double top = cursorPos.Y - cardSize.Height * 0.35;
        top = Math.Max(8, Math.Min(top, Math.Max(8, canvasH - cardSize.Height - 8)));

        Canvas.SetLeft(TooltipCard, left);
        Canvas.SetTop(TooltipCard, top);
    }

    internal void HideTooltip()
    {
        TooltipCard.Visibility = Visibility.Collapsed;
    }

    private static Border BuildSettlementTooltipBlock(PriceTrendSettlementPoint pt, int colorIndex, PriceTrendMetric metric)
    {
        string bgHex = pt.DeviationKind switch
        {
            SettlementDeviationKind.UnderweightDiscount => "#ECFDF5",
            SettlementDeviationKind.OverweightCapped => "#FFFBEB",
            _ => "#EFF6FF"
        };
        string borderHex = pt.DeviationKind switch
        {
            SettlementDeviationKind.UnderweightDiscount => "#A7F3D0",
            SettlementDeviationKind.OverweightCapped => "#FDE68A",
            _ => "#BFDBFE"
        };
        string tagFgHex = pt.DeviationKind switch
        {
            SettlementDeviationKind.UnderweightDiscount => "#047857",
            SettlementDeviationKind.OverweightCapped => "#B45309",
            _ => "#1D4ED8"
        };

        var panel = new StackPanel();

        // 第一行：供应商 + 状态标签
        var row1 = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
        var dot = new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Background = PriceTrendColorPalette.GetFrozenBrush(colorIndex),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0)
        };
        var supText = new TextBlock
        {
            Text = pt.SupplierName,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = CreateBrush("#111827"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var leftStack = new StackPanel { Orientation = Orientation.Horizontal };
        leftStack.Children.Add(dot);
        leftStack.Children.Add(supText);

        var statusPill = new TextBlock
        {
            Text = pt.IsLocked ? $"{pt.DeviationKindDisplay} · 已锁定" : pt.DeviationKindDisplay,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = CreateBrush(tagFgHex),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        DockPanel.SetDock(statusPill, Dock.Right);
        row1.Children.Add(statusPill);
        row1.Children.Add(leftStack);
        panel.Children.Add(row1);

        // 第二行：实算单件价与基准偏离
        string priceLabel = metric == PriceTrendMetric.UnitNetPrice ? "实算未税件价" : "实算含税件价";
        string deltaText = pt.DeltaFromBaseline == 0m
            ? "（与封顶基准一致）"
            : $"（较封顶基准 {(pt.DeltaFromBaseline > 0m ? "+" : string.Empty)}{FinanceMath.FormatMetric(pt.DeltaFromBaseline)}）";

        var priceLine = new TextBlock
        {
            Text = $"{priceLabel}：¥ {FinanceMath.FormatMetric(pt.PlotPrice)}  {deltaText}",
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Foreground = CreateBrush("#111827"),
            Margin = new Thickness(0, 1, 0, 2)
        };
        Typography.SetNumeralAlignment(priceLine, FontNumeralAlignment.Tabular);
        panel.Children.Add(priceLine);

        // 第三行：单号/引用/规则与重量细节
        string weightInfo = pt.AppliedPricingMode == PricingMode.WeightCappedKg
            ? $"送货重 {FormatNullableDecimal(pt.DeliveryWeight)} kg / 图重 {FinanceMath.FormatMetric(pt.AppliedDrawingWeight)} kg · 计价重 {FinanceMath.FormatMetric(pt.BillableUnitWeight)} kg · 公斤价 ¥{FinanceMath.FormatMetric(pt.AppliedUnitPrice)}"
            : $"按数量固定 · 单价 ¥{FinanceMath.FormatMetric(pt.AppliedUnitPrice)}";

        panel.Children.Add(new TextBlock
        {
            Text = $"单号：{pt.DocNo}  |  引用：{(string.IsNullOrWhiteSpace(pt.RefDocNo) ? "-" : pt.RefDocNo)}  |  规则 #{pt.PriceRuleId}",
            FontSize = 11,
            Foreground = CreateBrush("#374151"),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"{weightInfo} · 数量 {FinanceMath.FormatMetric(pt.Quantity)} · 税率 {FinanceMath.FormatExact(pt.AppliedTaxRate * 100m)}% · 价税合计 ¥{FinanceMath.FormatAmount2(pt.GrossAmount)}",
            FontSize = 10.5,
            Foreground = CreateBrush("#4B5563"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 1, 0, 0)
        });

        return new Border
        {
            Background = CreateBrush(bgHex),
            BorderBrush = CreateBrush(borderHex),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 8, 6),
            Child = panel
        };
    }

    private static Border BuildSegmentTooltipRow(int colorIndex, PriceTrendSegment seg, bool isFocused, bool isVoided)
    {
        var outer = new Border
        {
            Background = isFocused ? CreateBrush("#F1F5F9") : Brushes.Transparent,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4, 3, 4, 3),
            Margin = new Thickness(0, 1, 0, 1)
        };

        var stack = new StackPanel();
        var topDock = new DockPanel();

        var priceText = new TextBlock
        {
            Text = $"¥ {FinanceMath.FormatMetric(seg.PlotPrice)}",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = isVoided ? CreateBrush("#6B7280") : CreateBrush("#111827"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        Typography.SetNumeralAlignment(priceText, FontNumeralAlignment.Tabular);
        DockPanel.SetDock(priceText, Dock.Right);
        topDock.Children.Add(priceText);

        var leftStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftStack.Children.Add(new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Background = isVoided ? CreateBrush("#9CA3AF") : PriceTrendColorPalette.GetFrozenBrush(colorIndex),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        leftStack.Children.Add(new TextBlock
        {
            Text = seg.SupplierName,
            FontSize = 11.5,
            FontWeight = isFocused ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = isVoided ? CreateBrush("#6B7280") : CreateBrush("#1F2937"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 200
        });
        leftStack.Children.Add(new TextBlock
        {
            Text = $" [{seg.PricingModeShort}]",
            FontSize = 10.5,
            Foreground = CreateBrush("#6B7280"),
            VerticalAlignment = VerticalAlignment.Center
        });
        topDock.Children.Add(leftStack);
        stack.Children.Add(topDock);

        string endText = seg.IsOpenEnded ? "长期有效" : $"{seg.EffectiveTo:yyyy-MM-dd}";
        string calcFormula = seg.PricingMode == PricingMode.WeightCappedKg
            ? $"公斤价 ¥{FinanceMath.FormatMetric(seg.RawUnitPrice)} × 图重 {FinanceMath.FormatMetric(seg.DrawingWeight)}kg = 含税 ¥{FinanceMath.FormatMetric(seg.BaselineUnitGrossPrice)} / 未税 ¥{FinanceMath.FormatMetric(seg.BaselineUnitNetPrice)}"
            : $"按件含税 ¥{FinanceMath.FormatMetric(seg.BaselineUnitGrossPrice)} / 未税 ¥{FinanceMath.FormatMetric(seg.BaselineUnitNetPrice)}";

        stack.Children.Add(new TextBlock
        {
            Text = $"#{seg.RuleId} · {seg.EffectiveFrom:yyyy-MM-dd} ~ {endText} · 税率 {FinanceMath.FormatExact(seg.TaxRate * 100m)}%",
            FontSize = 10.5,
            Foreground = CreateBrush("#6B7280"),
            Margin = new Thickness(14, 1, 0, 0)
        });
        stack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(seg.PriceRemark) ? calcFormula : $"{calcFormula} · {seg.PriceRemark}",
            FontSize = 10.5,
            Foreground = CreateBrush("#4B5563"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(14, 0, 0, 0)
        });

        outer.Child = stack;
        return outer;
    }

    private static string FormatNullableDecimal(decimal? value) =>
        value.HasValue ? FinanceMath.FormatMetric(value.Value) : "-";

    private static SolidColorBrush CreateBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// 纯 WPF 原生矢量绘图内核（无外部依赖，直接基于 DrawingContext 渲染高 DPI 清晰阶梯图与散点层）。
    /// </summary>
}
