using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using FinTally.App.Helpers;
using FinTally.App.Services;
using FinTally.App.Views;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Application.Services;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;
using Microsoft.Win32;
using Serilog;

namespace FinTally.App.ViewModels;

public sealed record FilterOption<T>(T Value, string DisplayName);

public sealed partial class PurchaseConflictRowViewModel : ObservableObject
{
    public static IReadOnlyList<FilterOption<PricingMode>> PricingModeChoices { get; } =
    [
        new(PricingMode.FixedUnitPrice, "按数量计价"),
        new(PricingMode.WeightCappedKg, "按公斤计价")
    ];

    public PurchasePreviewItem Source { get; }
    private readonly Action? _onOverwriteChanged;

    [ObservableProperty] private bool _overwriteExisting;
    [ObservableProperty] private PricingMode _selectedPricingMode;
    private readonly PricingMode? _initialPricingMode;

    public bool IsConflict => Source.Bucket == ImportRowBucket.Conflict;
    public bool CanOverwrite => IsConflict && Source.ExistingSnapshot?.IsLocked != true;
    public bool HasRemarkWarning => !string.IsNullOrWhiteSpace(Source.RemarkWarning);
    public bool CanEditPricingMode => Source.Bucket is ImportRowBucket.New or ImportRowBucket.Conflict;
    public bool IsPricingModeOverridden => _initialPricingMode != SelectedPricingMode;

    public string BucketLabel => Source.Bucket switch
    {
        ImportRowBucket.New => HasRemarkWarning ? "⚠ 新增(备注提示)" : "🟢 新增",
        ImportRowBucket.Duplicate => "🟡 重复(跳过)",
        ImportRowBucket.Conflict => Source.ExistingSnapshot?.IsLocked == true ? "🔒 冲突(已锁定)" : "🟠 变更冲突",
        ImportRowBucket.Invalid => "🔴 异常阻断",
        _ => Source.Bucket.ToDisplayText()
    };

    public string CombinedNote => string.IsNullOrWhiteSpace(Source.RemarkWarning)
        ? Source.Reason
        : string.IsNullOrWhiteSpace(Source.Reason)
            ? $"⚠ {Source.RemarkWarning}"
            : $"{Source.Reason} | ⚠ {Source.RemarkWarning}";

    public string ExistingSummary => Source.ExistingSnapshot is null
        ? "-"
        : $"原数量 {FinanceMath.FormatMetric(Source.ExistingSnapshot.Quantity)} / 原实重 {(Source.ExistingSnapshot.DeliveryWeight.HasValue ? FinanceMath.FormatMetric(Source.ExistingSnapshot.DeliveryWeight.Value) : "无")} (批次 {Source.ExistingSnapshot.BatchNo})";

    public PurchaseConflictRowViewModel(PurchasePreviewItem source, Action? onOverwriteChanged = null)
    {
        Source = source;
        _onOverwriteChanged = onOverwriteChanged;
        _initialPricingMode = source.InferredPricingMode;
        _selectedPricingMode = source.InferredPricingMode ?? PricingMode.FixedUnitPrice;
    }

    partial void OnOverwriteExistingChanged(bool value) => _onOverwriteChanged?.Invoke();
}

public sealed partial class PurchaseImportPreviewViewModel : ObservableObject
{
    private readonly IImportIssuesExporter _issuesExporter;
    private readonly IExportedFileOpener _fileOpener;
    private readonly List<PurchaseConflictRowViewModel> _allRows = [];

    public PurchaseImportPreview Preview { get; }
    public ObservableCollection<PurchaseConflictRowViewModel> Rows { get; } = [];
    public ObservableCollection<string> Warnings { get; } = [];

    [ObservableProperty] private string _bucketFilter = "ALL";
    [ObservableProperty] private string _exportStatusText = string.Empty;

    public int CheckedOverwriteCount => _allRows.Count(r => r.IsConflict && r.CanOverwrite && r.OverwriteExisting);

    // P2-6：精确判断可提交条件（无新增且未勾选冲突覆盖时禁止点击提交！）
    public bool CanCommit => !Preview.IsExactFileDuplicate
                             && Preview.InvalidCount == 0
                             && (Preview.NewCount > 0 || CheckedOverwriteCount > 0);

    public bool HasIssuesToExport => Preview.InvalidCount > 0 || Preview.ConflictCount > 0 || Preview.DuplicateCount > 0 || Preview.RemarkWarningCount > 0;
    public bool ShowDuplicateBanner => Preview.IsExactFileDuplicate;
    public bool ShowRemarkWarningBanner => !Preview.IsExactFileDuplicate && Preview.RemarkWarningCount > 0;

    public string RemarkWarningBannerText => Preview.RemarkWarningCount > 0
        ? $"【备注格式提示】发现 {Preview.RemarkWarningCount} 行备注栏为非「如 1.2Kg/件」格式（已在下表黄色高亮）。系统默认按数量计价，您可在「计价方式」列核对或切换，也可筛选「仅看备注格式提示」逐行复核。"
        : string.Empty;

    public string DuplicateBannerText => Preview.IsExactFileDuplicate
        ? $"【文件级防重拦截】该文件已于 {Preview.DuplicateImportedAt} 在批次 {Preview.DuplicateBatchNo} 导入过，禁止重复导入。"
        : string.Empty;

    public string HeaderSummary =>
        $"文件：{Preview.FileName}  |  识别采购开单：{Preview.VoucherCount} 张  |  总明细：{Preview.Items.Count} 行";

    public PurchaseImportPreviewViewModel(
        PurchaseImportPreview preview,
        IImportIssuesExporter issuesExporter,
        IExportedFileOpener fileOpener)
    {
        Preview = preview;
        _issuesExporter = issuesExporter;
        _fileOpener = fileOpener;

        foreach (string w in preview.Warnings)
        {
            Warnings.Add(w);
        }

        foreach (PurchasePreviewItem item in preview.Items)
        {
            _allRows.Add(new PurchaseConflictRowViewModel(item, () =>
            {
                OnPropertyChanged(nameof(CheckedOverwriteCount));
                OnPropertyChanged(nameof(CanCommit));
            }));
        }

        ReloadFilteredRows();
    }

    partial void OnBucketFilterChanged(string value) => ReloadFilteredRows();

    private void ReloadFilteredRows()
    {
        Rows.Clear();

        IEnumerable<PurchaseConflictRowViewModel> filtered = BucketFilter switch
        {
            "NEW" => _allRows.Where(r => r.Source.Bucket == ImportRowBucket.New),
            "DUPLICATE" => _allRows.Where(r => r.Source.Bucket == ImportRowBucket.Duplicate),
            "CONFLICT" => _allRows.Where(r => r.Source.Bucket == ImportRowBucket.Conflict),
            "INVALID" => _allRows.Where(r => r.Source.Bucket == ImportRowBucket.Invalid),
            "REMARK_WARN" => _allRows.Where(r => r.HasRemarkWarning),
            _ => _allRows
        };

        foreach (PurchaseConflictRowViewModel row in filtered)
        {
            Rows.Add(row);
        }
    }

    [RelayCommand]
    private async Task ExportIssuesAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出采购导入异常/冲突清单 (.xlsx)",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = $"采购导入异常冲突清单_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx"
        };

        if (dialog.ShowDialog() != true) return;

        await _issuesExporter.ExportPurchaseIssuesAsync(dialog.FileName, Preview);
        ExportedFileActionResult action = await _fileOpener.HandleExportedFileAsync(dialog.FileName);
        ExportStatusText = $"已导出异常/冲突清单：{Path.GetFileName(dialog.FileName)}{action.StatusSuffix}";
    }

    public IReadOnlyDictionary<string, ConflictDecision> BuildConflictDecisions()
    {
        var dict = new Dictionary<string, ConflictDecision>(StringComparer.Ordinal);
        foreach (PurchaseConflictRowViewModel row in _allRows.Where(r => r.IsConflict))
        {
            dict[row.Source.BusinessKey] = row.OverwriteExisting && row.CanOverwrite
                ? ConflictDecision.OverwriteAndRecalculate
                : ConflictDecision.SkipKeepExisting;
        }

        return dict;
    }

    public IReadOnlyDictionary<string, PricingMode> BuildPricingModeOverrides()
    {
        var dict = new Dictionary<string, PricingMode>(StringComparer.Ordinal);
        foreach (PurchaseConflictRowViewModel row in _allRows.Where(r => r.CanEditPricingMode && r.IsPricingModeOverridden))
        {
            dict[row.Source.BusinessKey] = row.SelectedPricingMode;
        }

        return dict;
    }
}

public sealed partial class PurchaseManagementViewModel : ObservableObject, IRecipient<DatabaseRestoredMessage>
{
    private const int PageSize = 500;

    private readonly PurchaseImportService _importService;
    private readonly MaterialImportService _materialImportService;
    private readonly PurchaseQueryExportService _queryExportService;
    private readonly SupplierManagementService _supplierService;
    private readonly IImportIssuesExporter _issuesExporter;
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
    public ObservableCollection<PurchaseDetailView> Items { get; } = [];
    public ObservableCollection<ImportBatch> RecentBatches { get; } = [];

    [ObservableProperty] private FilterOption<long?>? _selectedSupplier;
    [ObservableProperty] private FilterOption<long?>? _selectedBatch;
    [ObservableProperty] private DateTime? _dateFrom;
    [ObservableProperty] private DateTime? _dateTo;
    [ObservableProperty] private bool _filterByRefYearMonth;
    [ObservableProperty] private string _keyword = string.Empty;
    [ObservableProperty] private ImportBatch? _selectedBatchForRevert;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PageInfoDisplay))] [NotifyPropertyChangedFor(nameof(CanPrevPage))] [NotifyPropertyChangedFor(nameof(CanNextPage))] private int _currentPage = 1;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PageInfoDisplay))] [NotifyPropertyChangedFor(nameof(CanPrevPage))] [NotifyPropertyChangedFor(nameof(CanNextPage))] private int _totalPages = 1;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PageInfoDisplay))] private long _totalRowCount;
    [ObservableProperty] private string _totalQtyDisplay = "0";
    [ObservableProperty] private string _totalNetDisplay = "0.00";
    [ObservableProperty] private string _totalTaxDisplay = "0.00";
    [ObservableProperty] private string _totalGrossDisplay = "0.00";
    [ObservableProperty] private string _statusMessage = "就绪：支持导入第三方采购开单 (.xlsx) 及导出标准采购开单";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsNotBusy))] [NotifyPropertyChangedFor(nameof(IsAutoQuerySuppressed))] [NotifyPropertyChangedFor(nameof(CanPrevPage))] [NotifyPropertyChangedFor(nameof(CanNextPage))] private bool _isBusy;

    public bool IsNotBusy => !IsBusy;
    public bool IsAutoQuerySuppressed => IsBusy || _suppressAutoQueryDepth > 0;
    public bool CanPrevPage => CurrentPage > 1 && !IsBusy && !_isQueryRunning;
    public bool CanNextPage => CurrentPage < TotalPages && !IsBusy && !_isQueryRunning;
    public string PageInfoDisplay => $"第 {CurrentPage} / {Math.Max(1, TotalPages)} 页（每页 {PageSize} 条，共 {TotalRowCount} 条）";

    public PurchaseManagementViewModel(
        PurchaseImportService importService,
        MaterialImportService materialImportService,
        PurchaseQueryExportService queryExportService,
        SupplierManagementService supplierService,
        IImportIssuesExporter issuesExporter,
        IExportedFileOpener fileOpener)
    {
        _importService = importService;
        _materialImportService = materialImportService;
        _queryExportService = queryExportService;
        _supplierService = supplierService;
        _issuesExporter = issuesExporter;
        _fileOpener = fileOpener;

        WeakReferenceMessenger.Default.Register(this);
    }

    public void Receive(DatabaseRestoredMessage message)
    {
        CancelActiveQuery();
        SelectedBatchForRevert = null;
        CurrentPage = 1;
        TaskSafeRunner.FireAndForget(
            LoadAllAsync(),
            message.IsFullDataCleared ? "清空后重载采购数据" : "恢复后重载采购数据",
            err => StatusMessage = err);
    }

    [RelayCommand]
    public async Task LoadAllAsync()
    {
        if (IsBusy) return;
        CancelActiveQuery();
        IsBusy = true;
        try
        {
            await RefreshFilterOptionsAsync();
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
                    Log.Error(ex, "采购明细查询失败");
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
            DateFrom = null;
            DateTo = null;
            FilterByRefYearMonth = false;
            Keyword = string.Empty;
        }

        await QueryAsync();
    }

    [RelayCommand]
    private async Task ImportPurchaseFileAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择第三方财务系统导出的采购开单 (.xlsx)",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            Multiselect = false
        };

        if (dialog.ShowDialog() != true) return;

        CancelActiveQuery();
        IsBusy = true;
        using var cts = new CancellationTokenSource();
        _opCts = cts;
        try
        {
            StatusMessage = $"正在解析并执行三层防重预检：{Path.GetFileName(dialog.FileName)} ...";
            PurchaseImportPreview preview = await _importService.PreviewImportAsync(dialog.FileName, cts.Token);
            IsBusy = false;

            var previewVm = new PurchaseImportPreviewViewModel(preview, _issuesExporter, _fileOpener);
            var previewWin = new PurchaseImportPreviewWindow(previewVm)
            {
                Owner = System.Windows.Application.Current.MainWindow
            };

            if (previewWin.ShowDialog() != true)
            {
                StatusMessage = "已取消采购开单导入。";
                return;
            }

            IsBusy = true;
            StatusMessage = "正在执行导入前热备份并单事务原子写入数据库...";
            IReadOnlyDictionary<string, ConflictDecision> decisions = previewVm.BuildConflictDecisions();
            IReadOnlyDictionary<string, PricingMode> pricingOverrides = previewVm.BuildPricingModeOverrides();
            PurchaseImportCommitResult result = await _importService.CommitImportAsync(preview, decisions, cts.Token, pricingOverrides);

            StatusMessage = $"导入完成（批次 {result.BatchNo}）：新增单据 {result.VoucherCount} 张、新增 {result.InsertedRows} 行、覆盖冲突 {result.UpdatedRows} 行、跳过重复 {result.SkippedRows} 行。";
            await RefreshFilterOptionsAsync();
            CurrentPage = 1;
            await QueryInternalAsync();

            if (result.InsertedRows > 0 || result.UpdatedRows > 0)
            {
                if (AppEditionPolicy.IsModuleEnabled("accounting"))
                {
                    // P2-7：导入完成后一键直达财务核算中心引导闭环
                    MessageBoxResult jump = MessageBox.Show(
                        $"采购开单导入成功（批次 {result.BatchNo}，新增 {result.InsertedRows} 行，覆盖 {result.UpdatedRows} 行）。\n\n是否立即前往「财务核算中心」对本批次执行核算？",
                        "导入成功",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Information);
                    if (jump == MessageBoxResult.Yes)
                    {
                        WeakReferenceMessenger.Default.Send(new NavigateToAccountingBatchMessage(result.BatchId));
                    }
                }
                else
                {
                    MessageBox.Show(
                        $"采购开单导入成功（批次 {result.BatchNo}，新增单据 {result.VoucherCount} 张，新增 {result.InsertedRows} 行，覆盖 {result.UpdatedRows} 行）。",
                        "导入成功",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消采购开单导入操作。";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导入失败：{ex.Message}", "采购导入异常", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusMessage = $"导入失败：{ex.Message}";
        }
        finally
        {
            _opCts = null;
            IsBusy = false;
            NotifyPaginationChanged();
        }
    }

    [RelayCommand]
    private async Task ExportFormatAAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出标准采购开单 (.xlsx)",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = $"标准采购开单_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx"
        };

        if (dialog.ShowDialog() != true) return;

        CancelActiveQuery();
        IsBusy = true;
        using var cts = new CancellationTokenSource();
        _opCts = cts;
        try
        {
            PurchaseQueryFilter filter = BuildCurrentFilter(limit: int.MaxValue, offset: 0);
            (int voucherCount, int itemCount) = await _queryExportService.ExportFormatAAsync(dialog.FileName, filter, cts.Token);
            ExportedFileActionResult action = await _fileOpener.HandleExportedFileAsync(dialog.FileName, allowAutoOpen: true, ct: cts.Token);
            StatusMessage = $"标准采购开单导出成功：共 {voucherCount} 张单据、{itemCount} 行明细 → {Path.GetFileName(dialog.FileName)}{action.StatusSuffix}";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消标准采购开单导出操作。";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出失败：{ex.Message}", "标准采购开单导出异常", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _opCts = null;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExportSampleTemplateAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出标准采购开单示例模板 (.xlsx)",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = "标准采购开单_示例模板.xlsx"
        };

        if (dialog.ShowDialog() != true) return;

        await _queryExportService.ExportPurchaseSampleTemplateAsync(dialog.FileName);
        ExportedFileActionResult action = await _fileOpener.HandleExportedFileAsync(dialog.FileName);
        StatusMessage = $"已生成标准采购开单示例模板：{Path.GetFileName(dialog.FileName)}{action.StatusSuffix}";
    }

    [RelayCommand]
    private async Task RevertSelectedBatchAsync()
    {
        if (SelectedBatchForRevert is null)
        {
            MessageBox.Show("请先在批次列表中选择一条状态为「生效中」的导入批次。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (SelectedBatchForRevert.Status != BatchStatus.Active)
        {
            MessageBox.Show("仅支持撤销状态为「生效中」的导入批次。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string kindLabel = SelectedBatchForRevert.BatchType == BatchType.Purchase ? "采购开单" : "物料价格";
        MessageBoxResult confirm = MessageBox.Show(
            $"确定要撤销{kindLabel}批次「{SelectedBatchForRevert.BatchNo}」（来源：{SelectedBatchForRevert.SourceFile}）吗？\n\n系统将在撤销前自动创建热备份；采购批次将仅删除本批次新增行并自动还原被本批次覆盖的旧值；物料批次将删除未被核算引用的价格规则。",
            "确认撤销批次",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        CancelActiveQuery();
        IsBusy = true;
        try
        {
            int deleted = SelectedBatchForRevert.BatchType == BatchType.Purchase
                ? await _importService.RevertBatchAsync(SelectedBatchForRevert.Id, SelectedBatchForRevert.BatchNo)
                : await _materialImportService.RevertMaterialBatchAsync(SelectedBatchForRevert.Id, SelectedBatchForRevert.BatchNo);

            StatusMessage = $"已成功撤销{kindLabel}批次 {SelectedBatchForRevert.BatchNo}（删除 {deleted} 条记录）。";
            await RefreshFilterOptionsAsync();
            await QueryInternalAsync(updateStatus: false);
            WeakReferenceMessenger.Default.Send(new MaterialPriceRulesChangedMessage());
        }
        catch (Exception ex)
        {
            MessageBox.Show($"撤销失败：{ex.Message}", "批次撤销失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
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

    private async Task RefreshFilterOptionsAsync()
    {
        using (SuppressAutoQuery())
        {
            long? prevSupId = SelectedSupplier?.Value;
            long? prevBatchId = SelectedBatch?.Value;

            IReadOnlyList<SupplierWithAliases> suppliers = await _supplierService.GetAllAsync();
            SupplierOptions.Clear();
            SupplierOptions.Add(new FilterOption<long?>(null, "全部供应商"));
            foreach (SupplierWithAliases s in suppliers)
            {
                SupplierOptions.Add(new FilterOption<long?>(s.SupplierId, s.CanonicalName));
            }

            SelectedSupplier = SupplierOptions.FirstOrDefault(o => o.Value == prevSupId) ?? SupplierOptions[0];

            IReadOnlyList<ImportBatch> batches = await _importService.GetRecentBatchesAsync(100);
            RecentBatches.Clear();
            BatchOptions.Clear();
            BatchOptions.Add(new FilterOption<long?>(null, "全部采购批次"));

            foreach (ImportBatch b in batches)
            {
                RecentBatches.Add(b);
                if (b.BatchType == BatchType.Purchase && b.Status == BatchStatus.Active)
                {
                    BatchOptions.Add(new FilterOption<long?>(b.Id, $"{b.BatchNo} ({b.SourceFile})"));
                }
            }

            SelectedBatch = BatchOptions.FirstOrDefault(o => o.Value == prevBatchId) ?? BatchOptions[0];
        }
    }

    private async Task QueryInternalAsync(CancellationToken ct = default, bool updateStatus = true)
    {
        int offset = Math.Max(0, (CurrentPage - 1) * PageSize);
        PurchaseQueryFilter filter = BuildCurrentFilter(limit: PageSize, offset: offset);
        PurchaseTotalsSummary totals = await _queryExportService.QueryTotalsAsync(filter, ct);
        int computedTotalPages = Math.Max(1, (int)Math.Ceiling(totals.RowCount / (double)PageSize));
        if (CurrentPage > computedTotalPages)
        {
            CurrentPage = computedTotalPages;
            filter = BuildCurrentFilter(limit: PageSize, offset: (CurrentPage - 1) * PageSize);
        }

        IReadOnlyList<PurchaseDetailView> rows = await _queryExportService.QueryDetailsAsync(filter, ct);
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
        if (updateStatus)
        {
            StatusMessage = $"查询完成：命中 {totals.RowCount} 行（当前第 {CurrentPage}/{TotalPages} 页，本页展示 {rows.Count} 行）";
        }
    }

    private void NotifyPaginationChanged()
    {
        OnPropertyChanged(nameof(PageInfoDisplay));
        OnPropertyChanged(nameof(CanPrevPage));
        OnPropertyChanged(nameof(CanNextPage));
    }

    private PurchaseQueryFilter BuildCurrentFilter(int limit, int offset)
    {
        DateOnly? fromDate = DateFrom.HasValue ? DateOnly.FromDateTime(DateFrom.Value) : null;
        DateOnly? toDate = DateTo.HasValue ? DateOnly.FromDateTime(DateTo.Value) : null;

        return new PurchaseQueryFilter(
            SupplierId: SelectedSupplier?.Value,
            DocDateFrom: FilterByRefYearMonth ? null : fromDate,
            DocDateTo: FilterByRefYearMonth ? null : toDate,
            ImportBatchId: SelectedBatch?.Value,
            Keyword: string.IsNullOrWhiteSpace(Keyword) ? null : Keyword.Trim(),
            Limit: limit,
            Offset: offset,
            RefYearMonthFrom: FilterByRefYearMonth && fromDate.HasValue ? fromDate.Value.ToString("yyyy-MM") : null,
            RefYearMonthTo: FilterByRefYearMonth && toDate.HasValue ? toDate.Value.ToString("yyyy-MM") : null);
    }
}
