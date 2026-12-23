using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using FinTally.App.Helpers;
using FinTally.App.Services;
using FinTally.App.Views;
using FinTally.Application.Models;
using FinTally.Application.Services;
using FinTally.Domain.Engines;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;
using Microsoft.Win32;
using Serilog;

namespace FinTally.App.ViewModels;

public sealed partial class AccountingCenterViewModel : ObservableObject, IRecipient<DatabaseRestoredMessage>
{
    private const int PageSize = 500;

    private readonly AccountingService _accountingService;
    private readonly SupplierManagementService _supplierService;
    private readonly PurchaseImportService _purchaseImportService;
    private readonly IExportedFileOpener _fileOpener;
    private CancellationTokenSource? _opCts;
    private CancellationTokenSource? _queryCts;
    private int _suppressAutoQueryDepth;
    private bool _isQueryRunning;
    private bool _hasPendingAutoQuery;

    [RelayCommand]
    private void CancelOperation()
    {
        if (_opCts is not null && !_opCts.IsCancellationRequested)
        {
            _opCts.Cancel();
            StatusMessage = "正在取消当前后台任务，请稍候...";
        }
    }

    public ObservableCollection<FilterOption<long?>> SupplierOptions { get; } = [];
    public ObservableCollection<FilterOption<long?>> BatchOptions { get; } = [];
    public ObservableCollection<FilterOption<CalcStatus?>> StatusOptions { get; } = [];
    public ObservableCollection<PurchaseDetailView> Items { get; } = [];

    [ObservableProperty] private FilterOption<long?>? _selectedSupplier;
    [ObservableProperty] private FilterOption<long?>? _selectedBatch;
    [ObservableProperty] private FilterOption<CalcStatus?>? _selectedStatus;
    [ObservableProperty] private DateTime? _dateFrom;
    [ObservableProperty] private DateTime? _dateTo;
    [ObservableProperty] private bool _filterByRefYearMonth;
    [ObservableProperty] private string _keyword = string.Empty;

    [ObservableProperty] private PurchaseDetailView? _selectedItem;
    [ObservableProperty] private string _editDeliveryWeightText = string.Empty;
    [ObservableProperty] private string _editInvoiceNoText = string.Empty;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PageInfoDisplay))] [NotifyPropertyChangedFor(nameof(CanPrevPage))] [NotifyPropertyChangedFor(nameof(CanNextPage))] private int _currentPage = 1;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PageInfoDisplay))] [NotifyPropertyChangedFor(nameof(CanPrevPage))] [NotifyPropertyChangedFor(nameof(CanNextPage))] private int _totalPages = 1;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PageInfoDisplay))] private long _totalRowCount;
    [ObservableProperty] private string _totalQtyDisplay = "0";
    [ObservableProperty] private string _totalNetDisplay = "0.00";
    [ObservableProperty] private string _totalTaxDisplay = "0.00";
    [ObservableProperty] private string _totalGrossDisplay = "0.00";
    [ObservableProperty] private string _statusMessage = "就绪：按引用单号「年度-月份」自动匹配有效价格区间，执行公斤封顶与 2 位小数价税反算";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsNotBusy))] [NotifyPropertyChangedFor(nameof(IsAutoQuerySuppressed))] [NotifyPropertyChangedFor(nameof(CanPrevPage))] [NotifyPropertyChangedFor(nameof(CanNextPage))] private bool _isBusy;

    public bool IsNotBusy => !IsBusy;
    public bool IsAutoQuerySuppressed => IsBusy || _suppressAutoQueryDepth > 0;
    public bool CanPrevPage => CurrentPage > 1 && !IsBusy && !_isQueryRunning;
    public bool CanNextPage => CurrentPage < TotalPages && !IsBusy && !_isQueryRunning;
    public string PageInfoDisplay => $"第 {CurrentPage} / {Math.Max(1, TotalPages)} 页（共 {TotalRowCount} 条）";

    public AccountingCenterViewModel(
        AccountingService accountingService,
        SupplierManagementService supplierService,
        PurchaseImportService purchaseImportService,
        IExportedFileOpener fileOpener)
    {
        _accountingService = accountingService;
        _supplierService = supplierService;
        _purchaseImportService = purchaseImportService;
        _fileOpener = fileOpener;

        StatusOptions.Add(new FilterOption<CalcStatus?>(null, "全部状态"));
        StatusOptions.Add(new FilterOption<CalcStatus?>(CalcStatus.Calculated, "已核算"));
        StatusOptions.Add(new FilterOption<CalcStatus?>(CalcStatus.Pending, "待核算"));
        StatusOptions.Add(new FilterOption<CalcStatus?>(CalcStatus.MissingMaterial, "异常：缺物料档案"));
        StatusOptions.Add(new FilterOption<CalcStatus?>(CalcStatus.MissingPrice, "异常：批准单价为空"));
        StatusOptions.Add(new FilterOption<CalcStatus?>(CalcStatus.MissingWeight, "异常：缺送货重量"));
        StatusOptions.Add(new FilterOption<CalcStatus?>(CalcStatus.NoValidPrice, "异常：周期无有效价"));
        StatusOptions.Add(new FilterOption<CalcStatus?>(CalcStatus.ConflictPrice, "异常：月内多价冲突"));
        StatusOptions.Add(new FilterOption<CalcStatus?>(CalcStatus.PricingModeMismatch, "异常：计价模式不匹配"));
        SelectedStatus = StatusOptions[0];

        WeakReferenceMessenger.Default.Register(this);
    }

    public void Receive(DatabaseRestoredMessage message)
    {
        CancelActiveQuery();
        SelectedItem = null;
        CurrentPage = 1;
        TaskSafeRunner.FireAndForget(LoadAllAsync(), "恢复后重载财务核算数据", err => StatusMessage = err);
    }

    partial void OnSelectedItemChanged(PurchaseDetailView? value)
    {
        if (value is null)
        {
            EditDeliveryWeightText = string.Empty;
            EditInvoiceNoText = string.Empty;
            return;
        }

        EditDeliveryWeightText = value.DeliveryWeight.HasValue
            ? FinanceMath.FormatMetric(value.DeliveryWeight.Value)
            : string.Empty;
        EditInvoiceNoText = value.InvoiceNo ?? string.Empty;
    }

    public async Task LoadAndSelectBatchAsync(long batchId)
    {
        CancelActiveQuery();
        IsBusy = true;
        try
        {
            using (SuppressAutoQuery())
            {
                await RefreshFiltersAsync();
                SelectedBatch = BatchOptions.FirstOrDefault(b => b.Value == batchId) ?? BatchOptions[0];
                SelectedStatus = StatusOptions[0];
            }

            CurrentPage = 1;
            await QueryInternalAsync();
        }
        finally
        {
            IsBusy = false;
            NotifyPaginationChanged();
        }

        await RunPendingCalculationAsync();
    }

    [RelayCommand]
    public async Task LoadAllAsync()
    {
        if (IsBusy) return;
        CancelActiveQuery();
        IsBusy = true;
        try
        {
            await RefreshFiltersAsync();
            CurrentPage = 1;
            await QueryInternalAsync();
        }
        finally
        {
            IsBusy = false;
            NotifyPaginationChanged();
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task QueryAsync() => ExecutePagedQueryAsync(resetToFirstPage: true);

    [RelayCommand]
    private Task PrevPageAsync() =>
        CurrentPage > 1 ? ExecutePagedQueryAsync(resetToFirstPage: false, pageDelta: -1) : Task.CompletedTask;

    [RelayCommand]
    private Task NextPageAsync() =>
        CurrentPage < TotalPages ? ExecutePagedQueryAsync(resetToFirstPage: false, pageDelta: 1) : Task.CompletedTask;

    private async Task ExecutePagedQueryAsync(bool resetToFirstPage, int pageDelta = 0)
    {
        if (_isQueryRunning)
        {
            if (resetToFirstPage)
            {
                _hasPendingAutoQuery = true;
                CancelActiveQuery();
            }

            return;
        }

        if (IsBusy) return;

        _isQueryRunning = true;
        NotifyPaginationChanged();
        try
        {
            bool isFirstIteration = true;
            do
            {
                _hasPendingAutoQuery = false;
                CurrentPage = isFirstIteration && !resetToFirstPage
                    ? Math.Clamp(CurrentPage + pageDelta, 1, Math.Max(1, TotalPages))
                    : 1;
                isFirstIteration = false;

                using var queryCts = new CancellationTokenSource();
                _queryCts = queryCts;
                try
                {
                    await QueryInternalAsync(queryCts.Token);
                }
                catch (OperationCanceledException) when (_hasPendingAutoQuery)
                {
                    // 筛选条件已更新，立即按最新条件重查
                }
                catch (OperationCanceledException)
                {
                    // 被其他任务取消，静默结束
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "财务核算明细查询失败");
                    StatusMessage = $"查询失败：{ex.Message}";
                }
                finally
                {
                    if (ReferenceEquals(_queryCts, queryCts))
                    {
                        _queryCts = null;
                    }
                }
            }
            while (_hasPendingAutoQuery && !IsBusy);
        }
        finally
        {
            _isQueryRunning = false;
            NotifyPaginationChanged();
        }
    }

    [RelayCommand]
    private async Task ResetFilterAsync()
    {
        if (IsBusy) return;
        using (SuppressAutoQuery())
        {
            SelectedSupplier = SupplierOptions.FirstOrDefault();
            SelectedBatch = BatchOptions.FirstOrDefault();
            SelectedStatus = StatusOptions.FirstOrDefault();
            DateFrom = null;
            DateTo = null;
            FilterByRefYearMonth = false;
            Keyword = string.Empty;
        }

        await QueryAsync();
    }

    [RelayCommand]
    private async Task RunPendingCalculationAsync() =>
        await ExecuteCalculationAsync(includeAlreadyCalculated: false);

    [RelayCommand]
    private async Task RecalculateScopeAsync()
    {
        MessageBoxResult confirm = MessageBox.Show(
            "确定要对当前筛选范围内的所有【未锁定】采购明细重新核算吗？\n\n已核销锁定的历史明细将自动跳过保护。",
            "确认重新核算",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        await ExecuteCalculationAsync(includeAlreadyCalculated: true);
    }

    // P1-8：月内多价冲突人工裁决弹窗
    [RelayCommand]
    private async Task ResolveConflictPriceAsync()
    {
        if (SelectedItem is null)
        {
            MessageBox.Show("请先选中一条待裁决（尤其是「月内多价冲突」）的采购明细。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (SelectedItem.IsLocked)
        {
            MessageBox.Show("该明细已核销锁定，禁止人工裁决修改。", "锁定保护", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsBusy = true;
        try
        {
            IReadOnlyList<MaterialPriceRuleView> candidates =
                await _accountingService.GetCandidateRulesForItemAsync(SelectedItem.PurchaseItemId);
            IsBusy = false;

            if (candidates.Count == 0)
            {
                MessageBox.Show("当前供应商与规格在该周期内没有任何有效价格规则可供选择，请先前往「物料与价格」维护。", "无候选规则", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string desc = $"明细：{SelectedItem.DocNo} | {SelectedItem.MaterialName} ({SelectedItem.Spec}) | 引用单号：{SelectedItem.RefDocNo}（周期 {SelectedItem.RefYearMonth ?? SelectedItem.DocDate.ToString("yyyy-MM-dd")}）\n请选择该笔交付实际适用的价格版本：";
            var dlg = new ManualPriceRuleDialog(desc, candidates)
            {
                Owner = System.Windows.Application.Current.MainWindow
            };

            if (dlg.ShowDialog() != true || dlg.SelectedRule is null) return;

            IsBusy = true;
            PricingCalculationResult calc = await _accountingService.ApplyManualPriceRuleAsync(
                SelectedItem.PurchaseItemId, dlg.SelectedRule.RuleId);

            StatusMessage = $"已人工裁决适用规则 #{dlg.SelectedRule.RuleId}，价税合计 ¥{FinanceMath.FormatAmount2(calc.GrossAmount)}（人工指定价格版本）。";
            await QueryInternalAsync();
            WeakReferenceMessenger.Default.Send(new MaterialPriceRulesChangedMessage());
        }
        catch (Exception ex)
        {
            MessageBox.Show($"人工裁决失败：{ex.Message}", "裁决失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // P2-7：批量导入送货重量补录表 (.xlsx)
    [RelayCommand]
    private async Task BatchImportWeightsAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择送货重量批量补录表 (.xlsx)（需含：单号、引用单号、货品名称、规格、送货重量）",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            Multiselect = false
        };

        if (dialog.ShowDialog() != true) return;

        IsBusy = true;
        try
        {
            StatusMessage = $"正在批量补录送货重量并重算：{Path.GetFileName(dialog.FileName)} ...";
            (int parsed, int updated, AccountingRunSummary calc, IReadOnlyList<string> warnings) =
                await _accountingService.BatchImportDeliveryWeightsAsync(dialog.FileName);

            string warnText = warnings.Count > 0 ? $"（警告：{string.Join("；", warnings)}）" : string.Empty;
            StatusMessage = $"批量补重完成：解析 {parsed} 行，成功补录 {updated} 行未锁定明细，新核算成功 {calc.CalculatedCount} 行{warnText}。";
            await QueryInternalAsync();
            WeakReferenceMessenger.Default.Send(new MaterialPriceRulesChangedMessage());
        }
        catch (Exception ex)
        {
            MessageBox.Show($"批量补重失败：{ex.Message}", "异常", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveDeliveryWeightAsync()
    {
        if (SelectedItem is null)
        {
            MessageBox.Show("请先在表格中选中一条明细记录。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (SelectedItem.IsLocked)
        {
            MessageBox.Show("该明细已核销锁定，禁止修改送货重量。", "锁定保护", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!decimal.TryParse(EditDeliveryWeightText.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out decimal weight) || weight <= 0m)
        {
            MessageBox.Show("请输入有效的正数送货重量（kg，请使用小数点而非逗号）。", "输入无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsBusy = true;
        try
        {
            bool ok = await _accountingService.UpdateDeliveryWeightAndRecalculateAsync(SelectedItem.PurchaseItemId, weight);
            if (ok)
            {
                StatusMessage = $"已更新单号 {SelectedItem.DocNo} / {SelectedItem.Spec} 的送货重量为 {FinanceMath.FormatMetric(weight)} kg 并完成自动重算。";
                await QueryInternalAsync();
                WeakReferenceMessenger.Default.Send(new MaterialPriceRulesChangedMessage());
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveInvoiceNoAsync()
    {
        if (SelectedItem is null)
        {
            MessageBox.Show("请先选中一条属于目标单据的明细记录。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        IsBusy = true;
        try
        {
            await _accountingService.UpdateVoucherInvoiceNoAsync(SelectedItem.VoucherId, EditInvoiceNoText);
            StatusMessage = $"已更新单据 {SelectedItem.DocNo} 的发票号为「{EditInvoiceNoText.Trim()}」。";
            await QueryInternalAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExportFormatAAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出财务核算标准采购开单（纵向拼接）",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = $"财务核算_标准采购开单_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx"
        };

        if (dialog.ShowDialog() != true) return;

        IsBusy = true;
        using var cts = new CancellationTokenSource();
        _opCts = cts;
        try
        {
            PurchaseQueryFilter filter = BuildQueryFilter(int.MaxValue, 0);
            (int vouchers, int items) = await _accountingService.ExportCalculatedFormatAAsync(dialog.FileName, filter, cts.Token);
            ExportedFileActionResult action = await _fileOpener.HandleExportedFileAsync(dialog.FileName, allowAutoOpen: true, ct: cts.Token);
            StatusMessage = $"标准采购开单核算导出成功：{vouchers} 张单据（{items} 行） → {Path.GetFileName(dialog.FileName)}{action.StatusSuffix}";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消标准采购开单导出。";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出失败：{ex.Message}", "导出异常", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _opCts = null;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExportFlatSummaryAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出财务核算明细平铺汇总表 (.xlsx)（超 1 万行自动启用 MiniExcel 流式导出）",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = $"财务核算汇总表_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx"
        };

        if (dialog.ShowDialog() != true) return;

        IsBusy = true;
        using var cts = new CancellationTokenSource();
        _opCts = cts;
        try
        {
            PurchaseQueryFilter filter = BuildQueryFilter(int.MaxValue, 0);
            int count = await _accountingService.ExportAccountingFlatSummaryAsync(dialog.FileName, filter, cts.Token);
            ExportedFileActionResult action = await _fileOpener.HandleExportedFileAsync(dialog.FileName, allowAutoOpen: true, ct: cts.Token);
            StatusMessage = $"核算明细汇总表导出成功：{count} 行 → {Path.GetFileName(dialog.FileName)}{action.StatusSuffix}";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消核算汇总表导出。";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出失败：{ex.Message}", "导出异常", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _opCts = null;
            IsBusy = false;
        }
    }

    private async Task ExecuteCalculationAsync(bool includeAlreadyCalculated)
    {
        if (IsBusy) return;
        CancelActiveQuery();
        IsBusy = true;
        using var cts = new CancellationTokenSource();
        _opCts = cts;
        try
        {
            StatusMessage = "正在按引用单号年月高速匹配物料有效价格并核算...";
            DateOnly? fromDate = DateFrom.HasValue ? DateOnly.FromDateTime(DateFrom.Value) : null;
            DateOnly? toDate = DateTo.HasValue ? DateOnly.FromDateTime(DateTo.Value) : null;

            var runFilter = new AccountingRunFilter(
                SupplierId: SelectedSupplier?.Value,
                DocDateFrom: FilterByRefYearMonth ? null : fromDate,
                DocDateTo: FilterByRefYearMonth ? null : toDate,
                ImportBatchId: SelectedBatch?.Value,
                IncludeAlreadyCalculated: includeAlreadyCalculated,
                RefYearMonthFrom: FilterByRefYearMonth && fromDate.HasValue ? fromDate.Value.ToString("yyyy-MM") : null,
                RefYearMonthTo: FilterByRefYearMonth && toDate.HasValue ? toDate.Value.ToString("yyyy-MM") : null);

            AccountingRunSummary summary = await _accountingService.RunCalculationAsync(runFilter, cts.Token);
            int totalErrors = summary.MissingMaterialCount + summary.MissingPriceCount
                + summary.MissingWeightCount + summary.NoValidPriceCount + summary.ConflictPriceCount;

            StatusMessage =
                $"核算完成（耗时 {summary.ElapsedMilliseconds}ms）：评估 {summary.TotalEvaluated} 行 · 成功 {summary.CalculatedCount} 行（超重封顶 {summary.OverweightCappedCount}）· 异常 {totalErrors} 行（缺物料 {summary.MissingMaterialCount}/缺单价 {summary.MissingPriceCount}/缺实重 {summary.MissingWeightCount}/无有效区间 {summary.NoValidPriceCount}/月内冲突 {summary.ConflictPriceCount}）· 锁定跳过 {summary.SkippedLockedCount}";

            await QueryInternalAsync();
            WeakReferenceMessenger.Default.Send(new MaterialPriceRulesChangedMessage());
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消批量核算操作。";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"批量核算失败：{ex.Message}", "核算异常", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _opCts = null;
            IsBusy = false;
            NotifyPaginationChanged();
        }
    }

    private IDisposable SuppressAutoQuery()
    {
        _suppressAutoQueryDepth++;
        OnPropertyChanged(nameof(IsAutoQuerySuppressed));
        return new DeferScope(() =>
        {
            _suppressAutoQueryDepth = Math.Max(0, _suppressAutoQueryDepth - 1);
            OnPropertyChanged(nameof(IsAutoQuerySuppressed));
        });
    }

    private void CancelActiveQuery()
    {
        CancellationTokenSource? cts = _queryCts;
        if (cts is not null && !cts.IsCancellationRequested)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    private async Task RefreshFiltersAsync()
    {
        using (SuppressAutoQuery())
        {
            long? prevSup = SelectedSupplier?.Value;
            long? prevBatch = SelectedBatch?.Value;

            IReadOnlyList<SupplierWithAliases> suppliers = await _supplierService.GetAllAsync();
            SupplierOptions.Clear();
            SupplierOptions.Add(new FilterOption<long?>(null, "全部供应商"));
            foreach (SupplierWithAliases s in suppliers)
            {
                SupplierOptions.Add(new FilterOption<long?>(s.SupplierId, s.CanonicalName));
            }

            SelectedSupplier = SupplierOptions.FirstOrDefault(o => o.Value == prevSup) ?? SupplierOptions[0];

            IReadOnlyList<ImportBatch> batches = await _purchaseImportService.GetRecentBatchesAsync(100);
            BatchOptions.Clear();
            BatchOptions.Add(new FilterOption<long?>(null, "全部采购批次"));
            foreach (ImportBatch b in batches.Where(x => x.BatchType == BatchType.Purchase && x.Status == BatchStatus.Active))
            {
                BatchOptions.Add(new FilterOption<long?>(b.Id, $"{b.BatchNo} ({b.SourceFile})"));
            }

            SelectedBatch = BatchOptions.FirstOrDefault(o => o.Value == prevBatch) ?? BatchOptions[0];
        }
    }

    private async Task QueryInternalAsync(CancellationToken ct = default)
    {
        int offset = Math.Max(0, (CurrentPage - 1) * PageSize);
        PurchaseQueryFilter filter = BuildQueryFilter(PageSize, offset);
        PurchaseTotalsSummary totals = await _accountingService.QueryTotalsAsync(filter, ct);
        int computedTotalPages = Math.Max(1, (int)Math.Ceiling(totals.RowCount / (double)PageSize));
        if (CurrentPage > computedTotalPages)
        {
            CurrentPage = computedTotalPages;
            filter = BuildQueryFilter(PageSize, (CurrentPage - 1) * PageSize);
        }

        IReadOnlyList<PurchaseDetailView> rows = await _accountingService.QueryDetailsAsync(filter, ct);
        ct.ThrowIfCancellationRequested();

        Items.Clear();
        foreach (PurchaseDetailView row in rows)
        {
            Items.Add(row);
        }

        TotalRowCount = totals.RowCount;
        TotalPages = computedTotalPages;
        TotalQtyDisplay = FinanceMath.FormatMetric(totals.TotalQuantity);
        TotalNetDisplay = FinanceMath.FormatAmount2(totals.TotalNetAmount);
        TotalTaxDisplay = FinanceMath.FormatAmount2(totals.TotalTaxAmount);
        TotalGrossDisplay = FinanceMath.FormatAmount2(totals.TotalGrossAmount);
    }

    private void NotifyPaginationChanged()
    {
        OnPropertyChanged(nameof(PageInfoDisplay));
        OnPropertyChanged(nameof(CanPrevPage));
        OnPropertyChanged(nameof(CanNextPage));
    }

    private PurchaseQueryFilter BuildQueryFilter(int limit, int offset)
    {
        DateOnly? fromDate = DateFrom.HasValue ? DateOnly.FromDateTime(DateFrom.Value) : null;
        DateOnly? toDate = DateTo.HasValue ? DateOnly.FromDateTime(DateTo.Value) : null;

        return new PurchaseQueryFilter(
            SupplierId: SelectedSupplier?.Value,
            DocDateFrom: FilterByRefYearMonth ? null : fromDate,
            DocDateTo: FilterByRefYearMonth ? null : toDate,
            ImportBatchId: SelectedBatch?.Value,
            CalcStatus: SelectedStatus?.Value,
            Keyword: string.IsNullOrWhiteSpace(Keyword) ? null : Keyword.Trim(),
            Limit: limit,
            Offset: offset,
            RefYearMonthFrom: FilterByRefYearMonth && fromDate.HasValue ? fromDate.Value.ToString("yyyy-MM") : null,
            RefYearMonthTo: FilterByRefYearMonth && toDate.HasValue ? toDate.Value.ToString("yyyy-MM") : null);
    }
}
