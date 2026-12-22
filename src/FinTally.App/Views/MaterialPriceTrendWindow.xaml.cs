using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using FinTally.App.Helpers;
using FinTally.App.Services;
using FinTally.App.ViewModels;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace FinTally.App.Views;

public partial class MaterialPriceTrendWindow : FluentWindow
{
    private const int WmEraseBkgnd = 0x0014;
    private const int WmEnterSizeMove = 0x0231;
    private const int WmExitSizeMove = 0x0232;

    private readonly IExportedFileOpener _fileOpener;
    private HwndSource? _hwndSource;

    public MaterialPriceTrendViewModel ViewModel { get; }

    public MaterialPriceTrendWindow(MaterialPriceTrendViewModel viewModel, IExportedFileOpener fileOpener)
    {
        InitializeComponent();
        ViewModel = viewModel;
        _fileOpener = fileOpener;
        DataContext = viewModel;

        TrendChart.RuleClicked += OnChartRuleClicked;
        TrendChart.SettlementClicked += OnChartSettlementClicked;
        Closed += OnWindowClosed;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 消除 Windows 10/11 下自定义窗口边框在拖动宽度或四角调整尺寸时的背景擦除/黑边闪烁
        _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
        if (_hwndSource is not null)
        {
            if (_hwndSource.CompositionTarget is not null)
            {
                _hwndSource.CompositionTarget.BackgroundColor = Colors.White;
            }

            _hwndSource.AddHook(WndProc);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WmEraseBkgnd:
                // 阻止 Win32 GDI 在缩放帧间隙擦除窗口客户区引起闪烁
                handled = true;
                return new IntPtr(1);

            case WmEnterSizeMove:
                TrendChart.SetInteractiveResizing(true);
                break;

            case WmExitSizeMove:
                TrendChart.SetInteractiveResizing(false);
                break;
        }

        return IntPtr.Zero;
    }

    private void OnChartRuleClicked(long ruleId)
    {
        ViewModel.SelectRuleFromChart(ruleId);
        if (ViewModel.SelectedRuleRow is not null)
        {
            RulesDetailGrid.ScrollIntoView(ViewModel.SelectedRuleRow);
        }
    }

    private void OnChartSettlementClicked(long purchaseItemId)
    {
        ViewModel.SelectSettlementFromChart(purchaseItemId);
        if (ViewModel.SelectedSettlementRow is not null)
        {
            SettlementsDetailGrid.ScrollIntoView(ViewModel.SelectedSettlementRow);
        }
    }

    private void LegendChip_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SupplierTrendLegendItem item })
        {
            ViewModel.HighlightedSupplierId = item.SupplierId;
        }
    }

    private void LegendChip_MouseLeave(object sender, MouseEventArgs e)
    {
        ViewModel.HighlightedSupplierId = null;
    }

    private void ResetZoom_Click(object sender, RoutedEventArgs e)
    {
        TrendChart.ResetZoom();
    }

    private void ExportPng_Click(object sender, RoutedEventArgs e)
    {
        string spec = ViewModel.SelectedMaterial?.SpecCode ?? "物料";
        foreach (char invalid in System.IO.Path.GetInvalidFileNameChars())
        {
            spec = spec.Replace(invalid, '_');
        }

        var dialog = new SaveFileDialog
        {
            Title = "导出物料价格走势图 (.png)",
            Filter = "PNG 图片 (*.png)|*.png",
            DefaultExt = ".png",
            FileName = $"价格走势_{spec}_{DateTime.Now:yyyyMMdd_HHmmss}.png"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            TrendChart.ExportToPng(dialog.FileName);
            ViewModel.StatusMessage = $"已导出高清价格走势图（192 DPI）：{System.IO.Path.GetFileName(dialog.FileName)}，正在打开...";
            TaskSafeRunner.FireAndForget(
                HandleExportedPngAsync(dialog.FileName),
                "打开导出价格走势图",
                err => ViewModel.StatusMessage = err);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"导出走势图失败：{ex.Message}",
                "导出异常",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
        }
    }

    private async Task HandleExportedPngAsync(string filePath)
    {
        ExportedFileActionResult action = await _fileOpener.HandleExportedFileAsync(filePath);
        ViewModel.StatusMessage = $"已导出高清价格走势图（192 DPI）：{System.IO.Path.GetFileName(filePath)}{action.StatusSuffix}";
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }

        TrendChart.RuleClicked -= OnChartRuleClicked;
        TrendChart.SettlementClicked -= OnChartSettlementClicked;
        ViewModel.Dispose();
    }
}
