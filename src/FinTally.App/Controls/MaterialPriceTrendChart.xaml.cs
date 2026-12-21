using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FinTally.Domain.Engines;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.App.Controls;

public partial class MaterialPriceTrendChart : UserControl
{
    public static readonly DependencyProperty TrendModelProperty = DependencyProperty.Register(
        nameof(TrendModel),
        typeof(MaterialPriceTrendModel),
        typeof(MaterialPriceTrendChart),
        new PropertyMetadata(null, OnChartDataChanged));

    public static readonly DependencyProperty HiddenSupplierIdsProperty = DependencyProperty.Register(
        nameof(HiddenSupplierIds),
        typeof(IReadOnlySet<long>),
        typeof(MaterialPriceTrendChart),
        new PropertyMetadata(null, OnChartAppearanceChanged));

    public static readonly DependencyProperty HighlightedSupplierIdProperty = DependencyProperty.Register(
        nameof(HighlightedSupplierId),
        typeof(long?),
        typeof(MaterialPriceTrendChart),
        new PropertyMetadata(null, OnChartAppearanceChanged));

    public static readonly DependencyProperty SelectedRuleIdProperty = DependencyProperty.Register(
        nameof(SelectedRuleId),
        typeof(long?),
        typeof(MaterialPriceTrendChart),
        new PropertyMetadata(null, OnChartAppearanceChanged));

    public static readonly DependencyProperty SelectedPurchaseItemIdProperty = DependencyProperty.Register(
        nameof(SelectedPurchaseItemId),
        typeof(long?),
        typeof(MaterialPriceTrendChart),
        new PropertyMetadata(null, OnChartAppearanceChanged));

    public MaterialPriceTrendModel? TrendModel
    {
        get => (MaterialPriceTrendModel?)GetValue(TrendModelProperty);
        set => SetValue(TrendModelProperty, value);
    }

    public IReadOnlySet<long>? HiddenSupplierIds
    {
        get => (IReadOnlySet<long>?)GetValue(HiddenSupplierIdsProperty);
        set => SetValue(HiddenSupplierIdsProperty, value);
    }

    public long? HighlightedSupplierId
    {
        get => (long?)GetValue(HighlightedSupplierIdProperty);
        set => SetValue(HighlightedSupplierIdProperty, value);
    }

    public long? SelectedRuleId
    {
        get => (long?)GetValue(SelectedRuleIdProperty);
        set => SetValue(SelectedRuleIdProperty, value);
    }

    public long? SelectedPurchaseItemId
    {
        get => (long?)GetValue(SelectedPurchaseItemIdProperty);
        set => SetValue(SelectedPurchaseItemIdProperty, value);
    }

    public event Action<long>? RuleClicked;
    public event Action<long>? SettlementClicked;
    public event Action<bool>? ZoomStateChanged;

    private readonly PlotCanvas _plotCanvas;

    public MaterialPriceTrendChart()
    {
        InitializeComponent();
        _plotCanvas = new PlotCanvas(this);
        PlotHost.Content = _plotCanvas;
    }

    public void ResetZoom() => _plotCanvas.ResetZoom();

    public void SetInteractiveResizing(bool isResizing)
    {
        if (isResizing)
        {
            HideTooltip();
        }

        _plotCanvas.SetInteractiveResizing(isResizing);
    }

    public void ExportToPng(string filePath)
    {
        // 隐藏悬浮卡片后再以 192 DPI (2x) 矢量渲染导出清晰 PNG
        Visibility prevTooltip = TooltipCard.Visibility;
        Visibility prevZoomBadge = ZoomBadge.Visibility;
        TooltipCard.Visibility = Visibility.Collapsed;
        ZoomBadge.Visibility = Visibility.Collapsed;
        _plotCanvas.ClearHoverForExport();

        try
        {
            ChartOuterBorder.UpdateLayout();
            double width = Math.Max(ChartOuterBorder.ActualWidth, 640);
            double height = Math.Max(ChartOuterBorder.ActualHeight, 360);
            const double exportDpi = 192.0;
            int pixelWidth = (int)Math.Round(width * exportDpi / 96.0, MidpointRounding.AwayFromZero);
            int pixelHeight = (int)Math.Round(height * exportDpi / 96.0, MidpointRounding.AwayFromZero);

            var rtb = new RenderTargetBitmap(pixelWidth, pixelHeight, exportDpi, exportDpi, PixelFormats.Pbgra32);
            rtb.Render(ChartOuterBorder);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
            encoder.Save(fs);
        }
        finally
        {
            TooltipCard.Visibility = prevTooltip;
            ZoomBadge.Visibility = prevZoomBadge;
        }
    }

    private static void OnChartDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MaterialPriceTrendChart chart)
        {
            chart._plotCanvas.OnModelReplaced();
            chart.RefreshVisuals();
        }
    }

    private static void OnChartAppearanceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MaterialPriceTrendChart chart)
        {
            chart.RefreshVisuals();
        }
    }

    private void RefreshVisuals()
    {
        MaterialPriceTrendModel? model = TrendModel;
        bool hasVisibleSeries = model is not null && model.Series.Any(s => IsSupplierVisible(s.SupplierId) && s.HasAnyVisualData);

        if (model is null || !hasVisibleSeries)
        {
            EmptyStateOverlay.Visibility = Visibility.Visible;
            if (model is null)
            {
                EmptyTitleText.Text = "请选择物料以查看价格走势";
                EmptySubtitleText.Text = "在左侧或上方选择任意物料后，即可对比多供应商阶梯报价与历史实际结算单件价。";
            }
            else if (model.Summary.ExcludedFixedModeRuleCount > 0 && model.Metric == PriceTrendMetric.RawKgGrossPrice)
            {
                EmptyTitleText.Text = "该物料在「原始公斤含税价」口径下无可绘制规则";
                EmptySubtitleText.Text = $"已省略 {model.Summary.ExcludedFixedModeRuleCount} 条按数量固定单价规则，请切换至「单件基准含税价」或「单件基准未税价」。";
            }
            else if (model.Series.Count > 0 && !model.Series.Any(s => IsSupplierVisible(s.SupplierId)))
            {
                EmptyTitleText.Text = "已隐藏全部供应商折线";
                EmptySubtitleText.Text = "请在上方图例中重新勾选至少一家供应商以恢复显示。";
            }
            else
            {
                EmptyTitleText.Text = "当前筛选时间窗内暂无价格区间或结算记录";
                EmptySubtitleText.Text = "可点击「全部区间」或勾选「显示已作废规则」查看完整历史。";
            }

            TooltipCard.Visibility = Visibility.Collapsed;
        }
        else
        {
            EmptyStateOverlay.Visibility = Visibility.Collapsed;
        }

        _plotCanvas.InvalidateVisual();
    }

    internal bool IsSupplierVisible(long supplierId) =>
        HiddenSupplierIds is null || !HiddenSupplierIds.Contains(supplierId);

    internal void SetZoomBadgeVisible(bool isZoomed)
    {
        ZoomBadge.Visibility = isZoomed ? Visibility.Visible : Visibility.Collapsed;
        ZoomStateChanged?.Invoke(isZoomed);
    }

    internal void RaiseRuleClicked(long ruleId) => RuleClicked?.Invoke(ruleId);
    internal void RaiseSettlementClicked(long purchaseItemId) => SettlementClicked?.Invoke(purchaseItemId);

    private void ZoomBadge_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        ResetZoom();
        e.Handled = true;
    }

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
            : $"（较封顶基准 {(pt.DeltaFromBaseline > 0m ? "+" : string.Empty)}{FinanceMath.FormatExact(FinanceMath.RoundMetric(pt.DeltaFromBaseline))}）";

        var priceLine = new TextBlock
        {
            Text = $"{priceLabel}：¥ {FinanceMath.FormatExact(FinanceMath.RoundMetric(pt.PlotPrice))}  {deltaText}",
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Foreground = CreateBrush("#111827"),
            Margin = new Thickness(0, 1, 0, 2)
        };
        Typography.SetNumeralAlignment(priceLine, FontNumeralAlignment.Tabular);
        panel.Children.Add(priceLine);

        // 第三行：单号/引用/规则与重量细节
        string weightInfo = pt.AppliedPricingMode == PricingMode.WeightCappedKg
            ? $"送货重 {FormatNullableDecimal(pt.DeliveryWeight)} kg / 图重 {FinanceMath.FormatExact(pt.AppliedDrawingWeight)} kg · 计价重 {FinanceMath.FormatExact(pt.BillableUnitWeight)} kg · 公斤价 ¥{FinanceMath.FormatExact(pt.AppliedUnitPrice)}"
            : $"按数量固定 · 单价 ¥{FinanceMath.FormatExact(pt.AppliedUnitPrice)}";

        panel.Children.Add(new TextBlock
        {
            Text = $"单号：{pt.DocNo}  |  引用：{(string.IsNullOrWhiteSpace(pt.RefDocNo) ? "-" : pt.RefDocNo)}  |  规则 #{pt.PriceRuleId}",
            FontSize = 11,
            Foreground = CreateBrush("#374151"),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"{weightInfo} · 数量 {FinanceMath.FormatExact(pt.Quantity)} · 税率 {pt.AppliedTaxRate:P0} · 价税合计 ¥{FinanceMath.FormatAmount4(pt.GrossAmount)}",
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
            Text = $"¥ {FinanceMath.FormatExact(FinanceMath.RoundMetric(seg.PlotPrice))}",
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
            ? $"公斤价 ¥{FinanceMath.FormatExact(seg.RawUnitPrice)} × 图重 {FinanceMath.FormatExact(seg.DrawingWeight)}kg = 含税 ¥{FinanceMath.FormatExact(FinanceMath.RoundMetric(seg.BaselineUnitGrossPrice))} / 未税 ¥{FinanceMath.FormatExact(seg.BaselineUnitNetPrice)}"
            : $"按件含税 ¥{FinanceMath.FormatExact(seg.BaselineUnitGrossPrice)} / 未税 ¥{FinanceMath.FormatExact(seg.BaselineUnitNetPrice)}";

        stack.Children.Add(new TextBlock
        {
            Text = $"#{seg.RuleId} · {seg.EffectiveFrom:yyyy-MM-dd} ~ {endText} · 税率 {seg.TaxRate:P0}",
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
        value.HasValue ? FinanceMath.FormatExact(value.Value) : "-";

    private static SolidColorBrush CreateBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// 纯 WPF 原生矢量绘图内核（无外部依赖，直接基于 DrawingContext 渲染高 DPI 清晰阶梯图与散点层）。
    /// </summary>
    private sealed class PlotCanvas : FrameworkElement
    {
        private readonly MaterialPriceTrendChart _owner;
        private readonly Typeface _uiTypeface = new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private readonly Typeface _uiSemiBoldTypeface = new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        private static readonly Brush AxisTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)));
        private static readonly Brush SubtleTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)));
        private static readonly Brush PlotBackgroundBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)));
        private static readonly Brush PendingTrackBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFB, 0xEB)));
        private static readonly Brush PendingBarFillBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFE, 0xF3, 0xC7)));
        private static readonly Brush PendingTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x92, 0x40, 0x0E)));
        private static readonly Brush GapFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x28, 0x94, 0xA3, 0xB8)));
        private static readonly Brush VoidedBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xB8, 0x9C, 0xA3, 0xAF)));
        private static readonly Brush CrosshairPillBg = Freeze(new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B)));
        private static readonly Brush TodayPillBg = Freeze(new SolidColorBrush(Color.FromRgb(0xEE, 0xF2, 0xFF)));
        private static readonly Brush TodayPillFg = Freeze(new SolidColorBrush(Color.FromRgb(0x37, 0x30, 0xA3)));

        private static readonly Pen GridPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9))), 1.0));
        private static readonly Pen AxisPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0xD1, 0xD5, 0xDB))), 1.0));
        private static readonly Pen PendingBarPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06))), 1.0) { DashStyle = new DashStyle([3, 2], 0) });
        private static readonly Pen VoidedPen = Freeze(new Pen(VoidedBrush, 1.6) { DashStyle = new DashStyle([4, 3], 0) });
        private static readonly Pen CrosshairPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0x99, 0x47, 0x55, 0x69))), 1.0) { DashStyle = new DashStyle([4, 3], 0) });
        private static readonly Pen TodayPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0xAA, 0x63, 0x66, 0xF1))), 1.0) { DashStyle = new DashStyle([3, 3], 0) });
        private static readonly Pen WhiteHaloPen = Freeze(new Pen(Brushes.White, 1.5));

        private double? _zoomMinDay;
        private double? _zoomMaxDay;
        private bool _isPanning;
        private Point _panStartPoint;
        private double _panStartMinDay;
        private double _panStartMaxDay;
        private bool _movedDuringDrag;

        private Point? _hoverPoint;
        private DateOnly? _hoverDate;
        private PriceTrendSettlementPoint? _hoveredSettlement;
        private PriceTrendSegment? _hoveredSegment;

        private Rect _plotRect;
        private double _visibleMinDay;
        private double _visibleMaxDay;
        private decimal _yAxisMin;
        private decimal _yAxisMax;
        private double _pendingBandBottomY;
        private double _pendingBandHeight;

        private readonly List<(Point Center, PriceTrendSettlementPoint Point, int ColorIndex)> _renderedScatterHits = [];
        private readonly List<(double X1, double X2, double Y, PriceTrendSegment Segment, int ColorIndex)> _renderedSegmentHits = [];

        // 渲染期资源与刻度缓存：窗口拖拽缩放宽度/四角时跳过重复 Y 轴刻度与 DirectWrite 文本排版，消除重绘抖动
        private bool _isInteractiveResizing;
        private MaterialPriceTrendModel? _cachedYModel;
        private IReadOnlySet<long>? _cachedYHidden;
        private double _cachedYMinDay;
        private double _cachedYMaxDay;
        private double _cachedYDpi;
        private bool _cachedHasYData;
        private List<decimal>? _cachedYTicks;
        private decimal _cachedYAxisMin;
        private decimal _cachedYAxisMax;
        private int _cachedYDecimals;
        private double _cachedMaxYLabelWidth;
        private readonly Dictionary<(string Text, int FontSizeDeci, Brush Brush, bool Bold, int DpiCenti), FormattedText> _textCache = [];

        public PlotCanvas(MaterialPriceTrendChart owner)
        {
            _owner = owner;
            ClipToBounds = true;
            Focusable = true;
        }

        public void SetInteractiveResizing(bool isResizing)
        {
            _isInteractiveResizing = isResizing;
            if (isResizing)
            {
                _hoverPoint = null;
                _hoverDate = null;
                _hoveredSettlement = null;
                _hoveredSegment = null;
            }
            else
            {
                InvalidateVisual();
            }
        }

        public void OnModelReplaced()
        {
            _zoomMinDay = null;
            _zoomMaxDay = null;
            _hoverPoint = null;
            _hoverDate = null;
            _hoveredSettlement = null;
            _hoveredSegment = null;
            _cachedYModel = null;
            _cachedYTicks = null;
            _textCache.Clear();
            _owner.SetZoomBadgeVisible(false);
            _owner.HideTooltip();
        }

        public void ResetZoom()
        {
            _zoomMinDay = null;
            _zoomMaxDay = null;
            _owner.SetZoomBadgeVisible(false);
            InvalidateVisual();
        }

        public void ClearHoverForExport()
        {
            _hoverPoint = null;
            _hoverDate = null;
            _hoveredSettlement = null;
            _hoveredSegment = null;
            InvalidateVisual();
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            MaterialPriceTrendModel? model = _owner.TrendModel;
            if (model is null || _plotRect.Width <= 10) return;

            Point pos = e.GetPosition(this);
            if (!_plotRect.Contains(pos)) return;

            double fullMin = model.DisplayFrom.DayNumber;
            double fullMax = Math.Max(fullMin + 1, model.DisplayTo.DayNumber);
            double curMin = _zoomMinDay ?? fullMin;
            double curMax = _zoomMaxDay ?? fullMax;
            double span = curMax - curMin;

            double factor = e.Delta > 0 ? 0.78 : 1.28;
            double newSpan = Math.Clamp(span * factor, 14.0, fullMax - fullMin);
            if (newSpan >= fullMax - fullMin - 0.5)
            {
                ResetZoom();
                e.Handled = true;
                return;
            }

            double cursorRatio = Math.Clamp((pos.X - _plotRect.Left) / _plotRect.Width, 0.0, 1.0);
            double anchorDay = curMin + span * cursorRatio;
            double newMin = anchorDay - newSpan * cursorRatio;
            double newMax = newMin + newSpan;

            if (newMin < fullMin)
            {
                newMin = fullMin;
                newMax = Math.Min(fullMax, fullMin + newSpan);
            }
            if (newMax > fullMax)
            {
                newMax = fullMax;
                newMin = Math.Max(fullMin, fullMax - newSpan);
            }

            _zoomMinDay = newMin;
            _zoomMaxDay = newMax;
            _owner.SetZoomBadgeVisible(true);
            InvalidateVisual();
            RefreshHover(pos);
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            Point pos = e.GetPosition(this);

            if (e.ClickCount == 2 && _plotRect.Contains(pos))
            {
                ResetZoom();
                e.Handled = true;
                return;
            }

            if (_plotRect.Contains(pos))
            {
                _isPanning = true;
                _movedDuringDrag = false;
                _panStartPoint = pos;
                _panStartMinDay = _visibleMinDay;
                _panStartMaxDay = _visibleMaxDay;
                CaptureMouse();
            }
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            Point pos = e.GetPosition(this);

            if (_isPanning)
            {
                _isPanning = false;
                ReleaseMouseCapture();
                Cursor = _plotRect.Contains(pos) ? Cursors.Cross : Cursors.Arrow;

                if (!_movedDuringDrag)
                {
                    // 单击命中散点或价格规则线段 → 联动下方表格选中
                    if (_hoveredSettlement is not null)
                    {
                        _owner.RaiseSettlementClicked(_hoveredSettlement.PurchaseItemId);
                    }
                    else if (_hoveredSegment is not null)
                    {
                        _owner.RaiseRuleClicked(_hoveredSegment.RuleId);
                    }
                }
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Point pos = e.GetPosition(this);
            MaterialPriceTrendModel? model = _owner.TrendModel;

            if (_isPanning && model is not null && _plotRect.Width > 10)
            {
                double dx = pos.X - _panStartPoint.X;
                if (Math.Abs(dx) > 3)
                {
                    _movedDuringDrag = true;
                }

                if (_zoomMinDay.HasValue && _zoomMaxDay.HasValue && _movedDuringDrag)
                {
                    Cursor = Cursors.Hand;
                    double fullMin = model.DisplayFrom.DayNumber;
                    double fullMax = Math.Max(fullMin + 1, model.DisplayTo.DayNumber);
                    double span = _panStartMaxDay - _panStartMinDay;
                    double deltaDays = -dx / _plotRect.Width * span;
                    double nextMin = _panStartMinDay + deltaDays;
                    double nextMax = nextMin + span;

                    if (nextMin < fullMin)
                    {
                        nextMin = fullMin;
                        nextMax = fullMin + span;
                    }
                    if (nextMax > fullMax)
                    {
                        nextMax = fullMax;
                        nextMin = fullMax - span;
                    }

                    _zoomMinDay = nextMin;
                    _zoomMaxDay = nextMax;
                    InvalidateVisual();
                }

                return;
            }

            if (_plotRect.Contains(pos))
            {
                Cursor = Cursors.Cross;
                RefreshHover(pos);
            }
            else
            {
                Cursor = Cursors.Arrow;
                if (_hoverPoint.HasValue)
                {
                    _hoverPoint = null;
                    _hoverDate = null;
                    _hoveredSettlement = null;
                    _hoveredSegment = null;
                    _owner.HideTooltip();
                    InvalidateVisual();
                }
            }
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            if (!_isPanning)
            {
                _hoverPoint = null;
                _hoverDate = null;
                _hoveredSettlement = null;
                _hoveredSegment = null;
                _owner.HideTooltip();
                InvalidateVisual();
            }
        }

        private void RefreshHover(Point pos)
        {
            MaterialPriceTrendModel? model = _owner.TrendModel;
            if (model is null || _plotRect.Width <= 10 || _plotRect.Height <= 10)
            {
                _owner.HideTooltip();
                return;
            }

            _hoverPoint = pos;

            // 1. 优先命中最近的历史实际结算散点（半径 11px 内）
            PriceTrendSettlementPoint? nearestScatter = null;
            double bestScatterDistSq = 11.0 * 11.0;
            foreach (var hit in _renderedScatterHits)
            {
                double dx = pos.X - hit.Center.X;
                double dy = pos.Y - hit.Center.Y;
                double d2 = dx * dx + dy * dy;
                if (d2 < bestScatterDistSq)
                {
                    bestScatterDistSq = d2;
                    nearestScatter = hit.Point;
                }
            }

            // 2. 命中最近的规则线段（垂直距离 10px 内）
            PriceTrendSegment? nearestSeg = null;
            double bestSegDist = 10.0;
            foreach (var segHit in _renderedSegmentHits)
            {
                if (pos.X >= segHit.X1 - 5 && pos.X <= segHit.X2 + 5)
                {
                    double dy = Math.Abs(pos.Y - segHit.Y);
                    if (dy < bestSegDist)
                    {
                        bestSegDist = dy;
                        nearestSeg = segHit.Segment;
                    }
                }
            }

            double ratio = Math.Clamp((pos.X - _plotRect.Left) / _plotRect.Width, 0.0, 1.0);
            double interpolatedDay = _visibleMinDay + (_visibleMaxDay - _visibleMinDay) * ratio;
            int rawDay = (int)Math.Round(interpolatedDay, MidpointRounding.AwayFromZero);
            rawDay = Math.Clamp(rawDay, DateOnly.MinValue.DayNumber, DateOnly.MaxValue.DayNumber);
            DateOnly hoveredDate = nearestScatter?.DocDate ?? DateOnly.FromDayNumber(rawDay);

            _hoverDate = hoveredDate;
            _hoveredSettlement = nearestScatter;
            _hoveredSegment = nearestSeg;

            var activeAtDate = new List<(SupplierPriceTrendSeries, PriceTrendSegment)>();
            var voidedAtDate = new List<(SupplierPriceTrendSeries, PriceTrendSegment)>();
            var pendingAtDate = new List<(SupplierPriceTrendSeries, PriceTrendPendingBand)>();

            foreach (SupplierPriceTrendSeries series in model.Series)
            {
                if (!_owner.IsSupplierVisible(series.SupplierId)) continue;

                foreach (PriceTrendSegment seg in series.ActiveSegments)
                {
                    if (seg.EffectiveFrom <= hoveredDate && seg.EffectiveTo >= hoveredDate)
                    {
                        activeAtDate.Add((series, seg));
                    }
                }

                foreach (PriceTrendSegment vseg in series.VoidedSegments)
                {
                    if (vseg.EffectiveFrom <= hoveredDate && vseg.EffectiveTo >= hoveredDate)
                    {
                        voidedAtDate.Add((series, vseg));
                    }
                }

                foreach (PriceTrendPendingBand band in series.PendingBands)
                {
                    if (band.EffectiveFrom <= hoveredDate && band.EffectiveTo >= hoveredDate)
                    {
                        pendingAtDate.Add((series, band));
                    }
                }
            }

            _owner.UpdateTooltip(pos, hoveredDate, nearestScatter, nearestSeg, activeAtDate, voidedAtDate, pendingAtDate, model);
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            _renderedScatterHits.Clear();
            _renderedSegmentHits.Clear();

            double width = ActualWidth;
            double height = ActualHeight;
            if (width < 120 || height < 100) return;

            dc.DrawRectangle(PlotBackgroundBrush, null, new Rect(0, 0, width, height));

            MaterialPriceTrendModel? model = _owner.TrendModel;
            if (model is null) return;

            List<SupplierPriceTrendSeries> visibleSeries = model.Series
                .Where(s => _owner.IsSupplierVisible(s.SupplierId) && s.HasAnyVisualData)
                .ToList();

            if (visibleSeries.Count == 0) return;

            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            // 检查是否存在可见的待批价区间（若有，在底轴上方预留 20px 专属待批提示带）
            bool hasPendingBands = visibleSeries.Any(s => s.PendingBands.Count > 0);
            _pendingBandHeight = hasPendingBands ? 20.0 : 0.0;

            double fullMinDay = model.DisplayFrom.DayNumber;
            double fullMaxDay = Math.Max(fullMinDay + 1.0, model.DisplayTo.DayNumber);
            _visibleMinDay = _zoomMinDay ?? fullMinDay;
            _visibleMaxDay = _zoomMaxDay ?? fullMaxDay;
            if (_visibleMaxDay <= _visibleMinDay) _visibleMaxDay = _visibleMinDay + 1.0;

            // 复用 Y 轴极值、刻度与最大标签宽度缓存（纯调整窗口尺寸时模型与可视区间未变，零重复计算）
            bool yCacheValid = ReferenceEquals(_cachedYModel, model)
                && ReferenceEquals(_cachedYHidden, _owner.HiddenSupplierIds)
                && _cachedYMinDay == _visibleMinDay
                && _cachedYMaxDay == _visibleMaxDay
                && _cachedYDpi == dpi
                && _cachedYTicks is not null;

            List<decimal> yTicks;
            int yDecimals;
            bool hasYData;
            double maxYLabelWidth;

            if (yCacheValid)
            {
                yTicks = _cachedYTicks!;
                _yAxisMin = _cachedYAxisMin;
                _yAxisMax = _cachedYAxisMax;
                yDecimals = _cachedYDecimals;
                hasYData = _cachedHasYData;
                maxYLabelWidth = _cachedMaxYLabelWidth;
            }
            else
            {
                (decimal yMinRaw, decimal yMaxRaw, bool computedHasYData) = ComputeVisibleYRange(visibleSeries, _visibleMinDay, _visibleMaxDay);
                yTicks = ComputeNiceYTicks(computedHasYData ? yMinRaw : 0m, computedHasYData ? yMaxRaw : 10m, out _yAxisMin, out _yAxisMax, out yDecimals);
                hasYData = computedHasYData;

                maxYLabelWidth = 42.0;
                foreach (decimal tick in yTicks)
                {
                    FormattedText ft = CreateText(FormatYTick(tick, yDecimals), 11, AxisTextBrush, dpi, bold: false);
                    if (ft.Width > maxYLabelWidth) maxYLabelWidth = ft.Width;
                }

                _cachedYModel = model;
                _cachedYHidden = _owner.HiddenSupplierIds;
                _cachedYMinDay = _visibleMinDay;
                _cachedYMaxDay = _visibleMaxDay;
                _cachedYDpi = dpi;
                _cachedYTicks = yTicks;
                _cachedYAxisMin = _yAxisMin;
                _cachedYAxisMax = _yAxisMax;
                _cachedYDecimals = yDecimals;
                _cachedHasYData = hasYData;
                _cachedMaxYLabelWidth = maxYLabelWidth;
            }

            double leftMargin = Math.Ceiling(maxYLabelWidth + 18.0);
            const double topMargin = 26.0;
            const double rightMargin = 24.0;
            const double bottomMargin = 32.0;

            double plotW = Math.Max(40.0, width - leftMargin - rightMargin);
            double plotH = Math.Max(40.0, height - topMargin - bottomMargin - _pendingBandHeight);
            _plotRect = new Rect(leftMargin, topMargin, plotW, plotH);
            _pendingBandBottomY = _plotRect.Bottom + _pendingBandHeight;

            // 绘制 Y 轴单位标题
            FormattedText unitHeader = CreateText(model.UnitLabel, 11, SubtleTextBrush, dpi, bold: true);
            dc.DrawText(unitHeader, new Point(10, 6));

            // 绘制水平网格线与 Y 轴刻度标签
            foreach (decimal tick in yTicks)
            {
                double y = PriceToY(tick);
                double snappedY = Math.Round(y, MidpointRounding.AwayFromZero) + 0.5;
                dc.DrawLine(GridPen, new Point(_plotRect.Left, snappedY), new Point(_plotRect.Right, snappedY));

                FormattedText label = CreateText(FormatYTick(tick, yDecimals), 11, AxisTextBrush, dpi, bold: false);
                dc.DrawText(label, new Point(_plotRect.Left - label.Width - 8, y - label.Height / 2.0));
            }

            // 绘制底部坐标轴线（位于待批带之下）与左侧坐标轴线
            double axisLeftX = Math.Round(_plotRect.Left, MidpointRounding.AwayFromZero) + 0.5;
            double axisBottomY = Math.Round(_pendingBandBottomY, MidpointRounding.AwayFromZero) + 0.5;
            dc.DrawLine(AxisPen, new Point(axisLeftX, _plotRect.Top), new Point(axisLeftX, axisBottomY));
            dc.DrawLine(AxisPen, new Point(axisLeftX, axisBottomY), new Point(_plotRect.Right, axisBottomY));

            // 绘制 X 轴日期刻度与柔和竖向网格
            DrawXAxisTicks(dc, dpi, axisBottomY);

            // 剪裁绘图区内部（包含待批提示带）
            var clipRect = new Rect(_plotRect.Left, _plotRect.Top - 2, _plotRect.Width + 2, _plotRect.Height + _pendingBandHeight + 4);
            dc.PushClip(new RectangleGeometry(clipRect));
            try
            {
                // 若存在待批提示带，先画浅底带与分隔线
                if (hasPendingBands)
                {
                    var pendingTrackRect = new Rect(_plotRect.Left, _plotRect.Bottom, _plotRect.Width, _pendingBandHeight);
                    dc.DrawRectangle(PendingTrackBgBrush, null, pendingTrackRect);
                    double sepY = Math.Round(_plotRect.Bottom, MidpointRounding.AwayFromZero) + 0.5;
                    dc.DrawLine(GridPen, new Point(_plotRect.Left, sepY), new Point(_plotRect.Right, sepY));
                }

                // 绘制「今日」参考竖线
                DateOnly today = DateOnly.FromDateTime(DateTime.Today);
                if (today.DayNumber >= _visibleMinDay && today.DayNumber <= _visibleMaxDay)
                {
                    double rawTodayX = DayToX(today.DayNumber);
                    double todayX = Math.Round(rawTodayX, MidpointRounding.AwayFromZero) + 0.5;
                    dc.DrawLine(TodayPen, new Point(todayX, _plotRect.Top), new Point(todayX, _pendingBandBottomY));

                    FormattedText todayText = CreateText("今日", 10, TodayPillFg, dpi, bold: true);
                    var pillRect = new Rect(todayX - todayText.Width / 2 - 5, _plotRect.Top + 2, todayText.Width + 10, todayText.Height + 2);
                    dc.DrawRoundedRectangle(TodayPillBg, null, pillRect, 4, 4);
                    dc.DrawText(todayText, new Point(pillRect.Left + 5, pillRect.Top + 1));
                }

                long? focusSupplierId = ResolveFocusedSupplierId(visibleSeries);

                // 当聚焦单个供应商（或仅有 1 家供应商）时，柔和标注其断档空窗区
                if (visibleSeries.Count == 1 || focusSupplierId.HasValue)
                {
                    foreach (SupplierPriceTrendSeries s in visibleSeries)
                    {
                        if (focusSupplierId.HasValue && s.SupplierId != focusSupplierId.Value) continue;
                        foreach (PriceTrendGap gap in s.Gaps)
                        {
                            double gx1 = Math.Max(_plotRect.Left, DayToX(gap.ClampedFrom.DayNumber));
                            double gx2 = Math.Min(_plotRect.Right, DayToX(gap.ClampedTo.DayNumber));
                            if (gx2 > gx1 + 2)
                            {
                                dc.DrawRectangle(GapFillBrush, null, new Rect(gx1, _plotRect.Top, gx2 - gx1, _plotRect.Height));
                                if (gx2 - gx1 >= 44)
                                {
                                    FormattedText gapFt = CreateText($"断档 {gap.GapDays}天", 10, SubtleTextBrush, dpi, bold: false);
                                    dc.DrawText(gapFt, new Point((gx1 + gx2 - gapFt.Width) / 2.0, _plotRect.Top + 4));
                                }
                            }
                        }
                    }
                }

                // 1. 绘制已作废历史报价（底层的柔和灰色虚线）
                foreach (SupplierPriceTrendSeries series in visibleSeries)
                {
                    foreach (PriceTrendSegment vseg in series.VoidedSegments)
                    {
                        if (!TryGetSegmentX(vseg.ClampedFrom, vseg.ClampedTo, out double x1, out double x2)) continue;
                        double y = PriceToY(vseg.PlotPrice);
                        dc.DrawLine(VoidedPen, new Point(x1, y), new Point(x2, y));
                        _renderedSegmentHits.Add((x1, x2, y, vseg, series.ColorIndex));
                    }
                }

                // 2. 绘制有效供应商阶梯折线（水平段 + 垂直阶跃 + 起止点 + 长期有效箭头）
                var openEndedLabelsToDraw = new List<(double Y, string Text, int ColorIndex, double Opacity)>();

                foreach (SupplierPriceTrendSeries series in visibleSeries)
                {
                    bool isDimmed = focusSupplierId.HasValue && series.SupplierId != focusSupplierId.Value;
                    double opacity = isDimmed ? 0.22 : 1.0;

                    Brush lineBrush = PriceTrendColorPalette.GetFrozenBrush(series.ColorIndex, opacity);
                    double baseThickness = focusSupplierId == series.SupplierId ? 3.0 : 2.3;
                    Pen segPen = PriceTrendColorPalette.GetFrozenPen(series.ColorIndex, baseThickness, opacity, dashed: false, roundCap: true);
                    Pen selectedSegPen = PriceTrendColorPalette.GetFrozenPen(series.ColorIndex, 3.4, opacity, dashed: false, roundCap: true);
                    Pen glowPen = PriceTrendColorPalette.GetFrozenPen(series.ColorIndex, 8.0, 0.26, dashed: false, roundCap: true);
                    Pen stepPen = PriceTrendColorPalette.GetFrozenPen(series.ColorIndex, 1.3, opacity * 0.65, dashed: true, roundCap: false);
                    Pen thinOutlinePen = PriceTrendColorPalette.GetFrozenPen(series.ColorIndex, 1.6, opacity, dashed: false, roundCap: false);

                    // 先画垂直阶跃虚线
                    foreach (PriceTrendStepTransition tr in series.StepTransitions)
                    {
                        if (tr.TransitionDate.DayNumber < _visibleMinDay || tr.TransitionDate.DayNumber > _visibleMaxDay) continue;
                        double x = DayToX(tr.TransitionDate.DayNumber);
                        double y1 = PriceToY(tr.FromPrice);
                        double y2 = PriceToY(tr.ToPrice);
                        dc.DrawLine(stepPen, new Point(x, y1), new Point(x, y2));

                        if (tr.DrawingWeightChanged || tr.PricingModeChanged)
                        {
                            // 图重或计价方式变更节点：画空心小菱形提示口径/图重变动
                            DrawDiamond(dc, new Point(x, y2), 4.5, Brushes.White, thinOutlinePen);
                        }
                    }

                    // 再画水平有效区间线段
                    foreach (PriceTrendSegment seg in series.ActiveSegments)
                    {
                        if (!TryGetSegmentX(seg.ClampedFrom, seg.ClampedTo, out double x1, out double x2)) continue;
                        double y = PriceToY(seg.PlotPrice);

                        bool isSelectedRule = _owner.SelectedRuleId.HasValue && _owner.SelectedRuleId.Value == seg.RuleId;
                        bool isHoveredRule = _hoveredSegment is not null && _hoveredSegment.RuleId == seg.RuleId;

                        if (isSelectedRule || isHoveredRule)
                        {
                            dc.DrawLine(glowPen, new Point(x1, y), new Point(x2, y));
                        }

                        dc.DrawLine(isSelectedRule ? selectedSegPen : segPen, new Point(x1, y), new Point(x2, y));

                        // 起始端点圆点
                        if (!seg.ExtendsBeforeWindow)
                        {
                            dc.DrawEllipse(lineBrush, WhiteHaloPen, new Point(x1, y), 3.4, 3.4);
                        }

                        // 终止端：长期有效向右箭头 vs 有限终止点
                        if (seg.IsOpenEnded && seg.ClampedTo.DayNumber >= _visibleMaxDay - 0.5)
                        {
                            DrawRightArrow(dc, new Point(Math.Min(_plotRect.Right - 2, x2), y), lineBrush);
                            openEndedLabelsToDraw.Add((y, "长期有效", series.ColorIndex, opacity));
                        }
                        else if (!seg.ExtendsBeyondWindow)
                        {
                            dc.DrawEllipse(Brushes.White, thinOutlinePen, new Point(x2, y), 2.8, 2.8);
                        }

                        if (!_isInteractiveResizing)
                        {
                            _renderedSegmentHits.Add((x1, x2, y, seg, series.ColorIndex));
                        }
                    }

                    // 底部待批价格时间带
                    if (hasPendingBands)
                    {
                        foreach (PriceTrendPendingBand band in series.PendingBands)
                        {
                            if (!TryGetSegmentX(band.ClampedFrom, band.ClampedTo, out double px1, out double px2)) continue;
                            var barRect = new Rect(px1, _plotRect.Bottom + 3, Math.Max(8.0, px2 - px1), _pendingBandHeight - 6);
                            dc.DrawRoundedRectangle(PendingBarFillBrush, PendingBarPen, barRect, 3, 3);
                            if (barRect.Width >= 56)
                            {
                                FormattedText ptFt = CreateText($"待批·{band.SupplierName}", 9.5, PendingTextBrush, dpi, bold: false);
                                if (ptFt.Width <= barRect.Width - 6)
                                {
                                    dc.DrawText(ptFt, new Point(barRect.Left + 4, barRect.Top + (barRect.Height - ptFt.Height) / 2.0));
                                }
                            }
                        }
                    }
                }

                if (!hasYData && hasPendingBands)
                {
                    FormattedText pendingOnlyHint = CreateText("当前仅有「待批价格」区间（见底部琥珀色标记带），补录单价后自动绘制走势线", 12, SubtleTextBrush, dpi, bold: false);
                    dc.DrawText(pendingOnlyHint, new Point(
                        _plotRect.Left + Math.Max(8.0, (_plotRect.Width - pendingOnlyHint.Width) / 2.0),
                        _plotRect.Top + Math.Max(8.0, (_plotRect.Height - pendingOnlyHint.Height) / 2.0)));
                }

                // 防重叠绘制右端「长期有效」紧凑标签（仅当不拥挤时）
                double lastBadgeY = -999;
                foreach (var lbl in openEndedLabelsToDraw.OrderBy(x => x.Y))
                {
                    if (Math.Abs(lbl.Y - lastBadgeY) < 16) continue;
                    Brush fg = PriceTrendColorPalette.GetFrozenBrush(lbl.ColorIndex, lbl.Opacity);
                    FormattedText ft = CreateText(lbl.Text, 9.5, fg, dpi, bold: true);
                    double tx = _plotRect.Right - ft.Width - 11;
                    double ty = Math.Clamp(lbl.Y - ft.Height - 3, _plotRect.Top + 2, _plotRect.Bottom - ft.Height - 2);
                    dc.DrawText(ft, new Point(tx, ty));
                    lastBadgeY = lbl.Y;
                }

                // 3. 绘制历史实际采购结算单件价散点叠加层
                foreach (SupplierPriceTrendSeries series in visibleSeries)
                {
                    if (series.SettlementPoints.Count == 0) continue;

                    bool isDimmed = focusSupplierId.HasValue && series.SupplierId != focusSupplierId.Value;
                    double opacity = isDimmed ? 0.22 : 0.95;
                    Brush fillBrush = PriceTrendColorPalette.GetFrozenBrush(series.ColorIndex, opacity);
                    Pen outlinePen = PriceTrendColorPalette.GetFrozenPen(series.ColorIndex, 1.8, opacity);
                    Pen deltaPen = PriceTrendColorPalette.GetFrozenPen(series.ColorIndex, 1.4, 0.75, dashed: true);

                    foreach (PriceTrendSettlementPoint pt in series.SettlementPoints)
                    {
                        if (pt.DocDate.DayNumber < _visibleMinDay || pt.DocDate.DayNumber > _visibleMaxDay) continue;

                        double sx = DayToX(pt.DocDate.DayNumber);
                        double sy = PriceToY(pt.PlotPrice);
                        var center = new Point(sx, sy);

                        bool isHovered = _hoveredSettlement is not null && _hoveredSettlement.PurchaseItemId == pt.PurchaseItemId;
                        bool isSelected = _owner.SelectedPurchaseItemId.HasValue && _owner.SelectedPurchaseItemId.Value == pt.PurchaseItemId;

                        // 若悬停或选中偏轻结算点，画一条极细的垂线直观指示其较封顶基准价的优惠落差
                        if ((isHovered || isSelected) && pt.DeltaFromBaseline != 0m)
                        {
                            double baseY = PriceToY(pt.BaselinePlotPrice);
                            dc.DrawLine(deltaPen, center, new Point(sx, baseY));
                        }

                        if (isHovered || isSelected)
                        {
                            Brush halo = PriceTrendColorPalette.GetFrozenBrush(series.ColorIndex, 0.25);
                            dc.DrawEllipse(halo, null, center, 9.5, 9.5);
                        }

                        switch (pt.DeviationKind)
                        {
                            case SettlementDeviationKind.OverweightCapped:
                                // 超重封顶：实心菱形 + 白色描边
                                DrawDiamond(dc, center, isHovered || isSelected ? 5.8 : 4.8, fillBrush, WhiteHaloPen);
                                break;
                            case SettlementDeviationKind.UnderweightDiscount:
                                // 送货偏轻（实际件价低于封顶基准）：白色中空圆环 + 彩色粗边，清晰区别于基准线
                                dc.DrawEllipse(Brushes.White, outlinePen, center, isHovered || isSelected ? 5.2 : 4.2, isHovered || isSelected ? 5.2 : 4.2);
                                break;
                            default:
                                // 正常基准结算：实心圆点 + 白色外框
                                dc.DrawEllipse(fillBrush, WhiteHaloPen, center, isHovered || isSelected ? 5.0 : 3.9, isHovered || isSelected ? 5.0 : 3.9);
                                break;
                        }

                        if (!_isInteractiveResizing)
                        {
                            _renderedScatterHits.Add((center, pt, series.ColorIndex));
                        }
                    }
                }

                // 4. 绘制鼠标悬停十字准星
                if (_hoverPoint.HasValue && _hoverDate.HasValue && _plotRect.Contains(_hoverPoint.Value))
                {
                    double cx = _hoveredSettlement is not null
                        ? DayToX(_hoveredSettlement.DocDate.DayNumber)
                        : _hoverPoint.Value.X;
                    double snappedCx = Math.Round(cx, MidpointRounding.AwayFromZero) + 0.5;
                    dc.DrawLine(CrosshairPen, new Point(snappedCx, _plotRect.Top), new Point(snappedCx, _pendingBandBottomY));

                    if (_hoveredSettlement is not null)
                    {
                        double rawCy = PriceToY(_hoveredSettlement.PlotPrice);
                        double cy = Math.Round(rawCy, MidpointRounding.AwayFromZero) + 0.5;
                        dc.DrawLine(CrosshairPen, new Point(_plotRect.Left, cy), new Point(_plotRect.Right, cy));
                    }
                }
            }
            finally
            {
                dc.Pop();
            }

            // 5. 在 X 轴下方绘制悬停日期深色胶囊（不受绘图区剪裁）
            if (_hoverPoint.HasValue && _hoverDate.HasValue && _plotRect.Contains(_hoverPoint.Value))
            {
                double cx = _hoveredSettlement is not null
                    ? DayToX(_hoveredSettlement.DocDate.DayNumber)
                    : _hoverPoint.Value.X;
                FormattedText datePillText = CreateText(_hoverDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), 10.5, Brushes.White, dpi, bold: true);
                double pillW = datePillText.Width + 12;
                double pillH = datePillText.Height + 4;
                double pillX = Math.Clamp(cx - pillW / 2.0, _plotRect.Left, Math.Max(_plotRect.Left, _plotRect.Right - pillW));
                var pillRect = new Rect(pillX, axisBottomY + 4, pillW, pillH);
                dc.DrawRoundedRectangle(CrosshairPillBg, null, pillRect, 4, 4);
                dc.DrawText(datePillText, new Point(pillRect.Left + 6, pillRect.Top + 2));
            }
        }

        private long? ResolveFocusedSupplierId(IReadOnlyList<SupplierPriceTrendSeries> visibleSeries)
        {
            if (_owner.HighlightedSupplierId.HasValue)
            {
                return _owner.HighlightedSupplierId.Value;
            }

            if (_owner.SelectedRuleId.HasValue)
            {
                long rid = _owner.SelectedRuleId.Value;
                foreach (SupplierPriceTrendSeries s in visibleSeries)
                {
                    if (s.ActiveSegments.Any(seg => seg.RuleId == rid) || s.VoidedSegments.Any(seg => seg.RuleId == rid))
                    {
                        return s.SupplierId;
                    }
                }
            }

            if (_owner.SelectedPurchaseItemId.HasValue)
            {
                long pid = _owner.SelectedPurchaseItemId.Value;
                foreach (SupplierPriceTrendSeries s in visibleSeries)
                {
                    if (s.SettlementPoints.Any(p => p.PurchaseItemId == pid))
                    {
                        return s.SupplierId;
                    }
                }
            }

            return null;
        }

        private void DrawXAxisTicks(DrawingContext dc, double dpi, double axisBottomY)
        {
            DateOnly startDate = DateOnly.FromDayNumber(Math.Clamp((int)Math.Floor(_visibleMinDay), DateOnly.MinValue.DayNumber, DateOnly.MaxValue.DayNumber));
            DateOnly endDate = DateOnly.FromDayNumber(Math.Clamp((int)Math.Ceiling(_visibleMaxDay), DateOnly.MinValue.DayNumber, DateOnly.MaxValue.DayNumber));
            double spanDays = Math.Max(1.0, _visibleMaxDay - _visibleMinDay);

            List<(DateOnly Date, string Label)> ticks = BuildCalendarTicks(startDate, endDate, spanDays);
            double lastRightEdge = double.NegativeInfinity;

            foreach ((DateOnly dt, string label) in ticks)
            {
                double x = DayToX(dt.DayNumber);
                if (x < _plotRect.Left - 1 || x > _plotRect.Right + 1) continue;

                double snappedX = Math.Round(x, MidpointRounding.AwayFromZero) + 0.5;
                dc.DrawLine(GridPen, new Point(snappedX, _plotRect.Top), new Point(snappedX, _pendingBandBottomY));
                dc.DrawLine(AxisPen, new Point(snappedX, axisBottomY), new Point(snappedX, axisBottomY + 4));

                FormattedText ft = CreateText(label, 10.5, AxisTextBrush, dpi, bold: false);
                double tx = Math.Clamp(x - ft.Width / 2.0, _plotRect.Left - 10, _plotRect.Right - ft.Width + 10);
                if (tx >= lastRightEdge + 12)
                {
                    dc.DrawText(ft, new Point(tx, axisBottomY + 6));
                    lastRightEdge = tx + ft.Width;
                }
            }
        }

        private static List<(DateOnly Date, string Label)> BuildCalendarTicks(DateOnly start, DateOnly end, double spanDays)
        {
            var ticks = new List<(DateOnly, string)>();

            if (spanDays <= 45)
            {
                int step = spanDays <= 18 ? 3 : 7;
                DateOnly cur = start;
                while (cur <= end)
                {
                    ticks.Add((cur, cur.ToString("MM-dd", CultureInfo.InvariantCulture)));
                    if (DateOnly.MaxValue.DayNumber - cur.DayNumber < step) break;
                    cur = cur.AddDays(step);
                }
                return ticks;
            }

            int monthStep = spanDays switch
            {
                <= 210 => 1,
                <= 420 => 2,
                <= 820 => 3,
                <= 1600 => 6,
                _ => 12
            };

            DateOnly firstMonth = new(start.Year, start.Month, 1);
            if (firstMonth < start)
            {
                firstMonth = firstMonth.AddMonths(1);
            }

            if (monthStep > 1)
            {
                int rem = (firstMonth.Month - 1) % monthStep;
                if (rem != 0)
                {
                    firstMonth = firstMonth.AddMonths(monthStep - rem);
                }
            }

            DateOnly cursor = firstMonth;
            while (cursor <= end)
            {
                string fmt = monthStep >= 12 ? "yyyy" : "yyyy-MM";
                ticks.Add((cursor, cursor.ToString(fmt, CultureInfo.InvariantCulture)));
                if (cursor.Year > 9990) break;
                cursor = cursor.AddMonths(monthStep);
            }

            if (ticks.Count < 2)
            {
                ticks.Clear();
                ticks.Add((start, start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
                ticks.Add((end, end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            }

            return ticks;
        }

        private static (decimal Min, decimal Max, bool HasData) ComputeVisibleYRange(
            IReadOnlyList<SupplierPriceTrendSeries> visibleSeries,
            double minDay,
            double maxDay)
        {
            decimal? min = null;
            decimal? max = null;

            foreach (SupplierPriceTrendSeries s in visibleSeries)
            {
                foreach (PriceTrendSegment seg in s.ActiveSegments)
                {
                    if (seg.ClampedTo.DayNumber < minDay || seg.ClampedFrom.DayNumber > maxDay) continue;
                    UpdateBounds(seg.PlotPrice, ref min, ref max);
                }

                foreach (PriceTrendSegment vseg in s.VoidedSegments)
                {
                    if (vseg.ClampedTo.DayNumber < minDay || vseg.ClampedFrom.DayNumber > maxDay) continue;
                    UpdateBounds(vseg.PlotPrice, ref min, ref max);
                }

                foreach (PriceTrendSettlementPoint pt in s.SettlementPoints)
                {
                    if (pt.DocDate.DayNumber < minDay || pt.DocDate.DayNumber > maxDay) continue;
                    UpdateBounds(pt.PlotPrice, ref min, ref max);
                }
            }

            return min.HasValue && max.HasValue
                ? (min.Value, max.Value, true)
                : (0m, 10m, false);
        }

        private static void UpdateBounds(decimal val, ref decimal? min, ref decimal? max)
        {
            if (!min.HasValue || val < min.Value) min = val;
            if (!max.HasValue || val > max.Value) max = val;
        }

        private static List<decimal> ComputeNiceYTicks(
            decimal dataMin,
            decimal dataMax,
            out decimal axisMin,
            out decimal axisMax,
            out int decimals)
        {
            decimal range = dataMax - dataMin;
            decimal paddedMin;
            decimal paddedMax;

            if (range <= 0m)
            {
                decimal pad = dataMax == 0m ? 1m : Math.Abs(dataMax) * 0.12m;
                if (pad < 0.01m) pad = 0.01m;
                paddedMin = Math.Max(0m, dataMin - pad);
                paddedMax = dataMax + pad;
            }
            else
            {
                decimal pad = range * 0.12m;
                paddedMin = Math.Max(0m, dataMin - pad);
                paddedMax = dataMax + pad;
            }

            decimal rawStep = (paddedMax - paddedMin) / 5m;
            decimal niceStep = ComputeNiceDecimalStep(rawStep);

            axisMin = Math.Floor(paddedMin / niceStep) * niceStep;
            if (axisMin < 0m) axisMin = 0m;
            axisMax = Math.Ceiling(paddedMax / niceStep) * niceStep;
            if (axisMax <= axisMin) axisMax = axisMin + niceStep;

            decimals = ResolveDecimalsForStep(niceStep);

            var ticks = new List<decimal>();
            decimal cur = axisMin;
            int guard = 0;
            while (cur <= axisMax + niceStep * 0.0001m && guard++ < 16)
            {
                ticks.Add(Math.Round(cur, decimals, MidpointRounding.AwayFromZero));
                cur += niceStep;
            }

            return ticks;
        }

        private static decimal ComputeNiceDecimalStep(decimal rawStep)
        {
            if (rawStep <= 0m) return 1m;

            decimal mag = 1m;
            while (rawStep / mag >= 10m) mag *= 10m;
            while (rawStep / mag < 1m && mag > 0.000001m) mag /= 10m;

            decimal norm = rawStep / mag;
            decimal mult = norm switch
            {
                <= 1.0m => 1m,
                <= 2.0m => 2m,
                <= 2.5m => 2.5m,
                <= 5.0m => 5m,
                _ => 10m
            };

            return mult * mag;
        }

        private static int ResolveDecimalsForStep(decimal step)
        {
            if (step >= 1m) return 2;
            if (step >= 0.1m) return 2;
            if (step >= 0.01m) return 3;
            return 4;
        }

        private static string FormatYTick(decimal value, int decimals) =>
            value.ToString($"N{decimals}", CultureInfo.InvariantCulture);

        private bool TryGetSegmentX(DateOnly clampedFrom, DateOnly clampedTo, out double x1, out double x2)
        {
            if (clampedTo.DayNumber < _visibleMinDay || clampedFrom.DayNumber > _visibleMaxDay)
            {
                x1 = x2 = 0;
                return false;
            }

            double d1 = Math.Max(_visibleMinDay, clampedFrom.DayNumber);
            double d2 = Math.Min(_visibleMaxDay, clampedTo.DayNumber);
            x1 = DayToX(d1);
            x2 = DayToX(d2);

            // 单日区间或极短区间保持至少 5px 可见横线
            if (x2 - x1 < 5.0)
            {
                double mid = (x1 + x2) / 2.0;
                x1 = Math.Max(_plotRect.Left, mid - 2.5);
                x2 = Math.Min(_plotRect.Right, mid + 2.5);
            }

            return true;
        }

        private double DayToX(double dayNumber)
        {
            double ratio = (dayNumber - _visibleMinDay) / Math.Max(1.0, _visibleMaxDay - _visibleMinDay);
            return _plotRect.Left + ratio * _plotRect.Width;
        }

        private double PriceToY(decimal price)
        {
            decimal span = _yAxisMax - _yAxisMin;
            double ratio = span <= 0m ? 0.5 : (double)((price - _yAxisMin) / span);
            return _plotRect.Bottom - ratio * _plotRect.Height;
        }

        private static void DrawDiamond(DrawingContext dc, Point center, double r, Brush fill, Pen stroke)
        {
            var geom = new StreamGeometry();
            using (StreamGeometryContext ctx = geom.Open())
            {
                ctx.BeginFigure(new Point(center.X, center.Y - r), true, true);
                ctx.LineTo(new Point(center.X + r, center.Y), true, false);
                ctx.LineTo(new Point(center.X, center.Y + r), true, false);
                ctx.LineTo(new Point(center.X - r, center.Y), true, false);
            }
            geom.Freeze();
            dc.DrawGeometry(fill, stroke, geom);
        }

        private static void DrawRightArrow(DrawingContext dc, Point tip, Brush fill)
        {
            var geom = new StreamGeometry();
            using (StreamGeometryContext ctx = geom.Open())
            {
                ctx.BeginFigure(tip, true, true);
                ctx.LineTo(new Point(tip.X - 7.5, tip.Y - 4.0), true, false);
                ctx.LineTo(new Point(tip.X - 7.5, tip.Y + 4.0), true, false);
            }
            geom.Freeze();
            dc.DrawGeometry(fill, null, geom);
        }

        private FormattedText CreateText(string text, double fontSize, Brush brush, double pixelsPerDip, bool bold)
        {
            double scaledFont = fontSize * 10.0;
            int fontDeci = (int)Math.Round(scaledFont, MidpointRounding.AwayFromZero);
            double scaledDpi = pixelsPerDip * 100.0;
            int dpiCenti = (int)Math.Round(scaledDpi, MidpointRounding.AwayFromZero);
            var key = (text, fontDeci, brush, bold, dpiCenti);

            if (_textCache.TryGetValue(key, out FormattedText? cached))
            {
                return cached;
            }

            if (_textCache.Count >= 256)
            {
                _textCache.Clear();
            }

            var created = new FormattedText(
                text,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                bold ? _uiSemiBoldTypeface : _uiTypeface,
                fontSize,
                brush,
                pixelsPerDip);

            _textCache[key] = created;
            return created;
        }

        private static T Freeze<T>(T freezable) where T : Freezable
        {
            freezable.Freeze();
            return freezable;
        }
    }
}
