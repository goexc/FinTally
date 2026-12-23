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

}
