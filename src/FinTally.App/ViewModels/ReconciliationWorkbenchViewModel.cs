using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using FinTally.App.Helpers;
using FinTally.App.Services;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Application.Services;
using FinTally.Domain.Engines;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;
using Microsoft.Win32;

namespace FinTally.App.ViewModels;

public sealed class ReconcileLineDisplayRow
{
    public ReconcileLineResult Source { get; }

    public string StatusBadge => Source.MatchStatus switch
    {
        ReconcileMatchStatus.Matched => "🟢 完全一致",
        ReconcileMatchStatus.MatchedTolerance => "🔵 尾差通过",
        ReconcileMatchStatus.QtyDiff => "🟠 数量不符",
        ReconcileMatchStatus.WeightDiff => "🟠 送货重不符",
        ReconcileMatchStatus.DeviationDiff => "🟠 偏差重不符",
        ReconcileMatchStatus.PriceOrAmountDiff => "🔴 金额不符",
        ReconcileMatchStatus.SupplierOnly => "🟣 供应商多出",
        ReconcileMatchStatus.InternalOnly => "🟡 我方多出",
        ReconcileMatchStatus.DuplicateInFile => "🔴 文件内重复",
        _ => Source.MatchStatus.ToDisplayText()
    };

    public string MatchTypeLabel => Source.MatchType switch
    {
        ReconcileMatchType.ExactKey => "精确键",
        ReconcileMatchType.FallbackKey => "降级键",
        _ => "未匹配"
    };

    public ReconcileMatchStatus MatchStatus => Source.MatchStatus;

    public bool IsDiscrepancy =>
        Source.MatchStatus is not (ReconcileMatchStatus.Matched or ReconcileMatchStatus.MatchedTolerance);

    public string DocNo => Source.DocNo;
    public string RefDocNo => Source.RefDocNo;
    public string MaterialName => Source.MaterialName;
    public string Spec => Source.Spec;
    public decimal? InternalQty => Source.InternalRow?.Quantity;
    public decimal? SupplierQty => Source.SupplierRow?.Quantity;
    public decimal? InternalWeight => Source.InternalRow?.DeliveryWeight;
    public decimal? SupplierWeight => Source.SupplierRow?.DeliveryWeight;
    public decimal? InternalDeviation => Source.InternalRow?.UnitWeightDeviation;
    public decimal? SupplierDeviation => Source.SupplierRow?.UnitWeightDeviation;
    public decimal? InternalGross => Source.InternalRow?.GrossAmount;
    public decimal? SupplierGross => Source.SupplierRow?.GrossAmount;
    public decimal? DiffGross => Source.DiffGross;
    public string DiffSummary => Source.DiffSummary;

    public ReconcileLineDisplayRow(ReconcileLineResult source)
    {
        Source = source;
    }
}

public sealed partial class ReconciliationWorkbenchViewModel : ObservableObject, IRecipient<DatabaseRestoredMessage>
{
    private readonly ReconciliationService _reconciliationService;
    private readonly SupplierManagementService _supplierService;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IExportedFileOpener _fileOpener;

    private CancellationTokenSource? _historyCts;
    private decimal _configuredTolerance;
    private ReconciliationRunOutcome? _currentOutcome;
    private List<ReconcileLineDisplayRow> _allLineRows = [];

    public ObservableCollection<FilterOption<long>> SupplierOptions { get; } = [];
    public ObservableCollection<ReconcileLineDisplayRow> DisplayedLines { get; } = [];
    public ObservableCollection<ReconcileSpecSummary> SpecSummaries { get; } = [];
    public ObservableCollection<ReconciliationSessionSummaryView> RecentSessions { get; } = [];
    public ObservableCollection<ReconciliationItemHistoryView> HistorySessionItems { get; } = [];
    public ObservableCollection<string> Warnings { get; } = [];

    [ObservableProperty] private FilterOption<long>? _selectedSupplier;
    [ObservableProperty] private DateTime? _dateFrom;
    [ObservableProperty] private DateTime? _dateTo;
    [ObservableProperty] private bool _filterByRefYearMonth;
    [ObservableProperty] private string _supplierFilePath = string.Empty;
    [ObservableProperty] private bool _allowCentTolerance;
    [ObservableProperty] private string _toleranceCheckboxText = "允许 ±0.01 元三项尾差通过";
    [ObservableProperty] private bool _onlyShowDiscrepancies;
    [ObservableProperty] private string _specFilterKeyword = string.Empty;
    [ObservableProperty] private int _selectedTabIndex;

    // 历史对账下钻与反核销 (P1-3 / P2-5)
    [ObservableProperty] private ReconciliationSessionSummaryView? _selectedHistorySession;
    [ObservableProperty] private ReconciliationItemHistoryView? _selectedHistoryItem;
    [ObservableProperty] private string _editResolutionNote = string.Empty;
    [ObservableProperty] private string _unconfirmReason = string.Empty;

    [ObservableProperty] private string _countSummaryText = "0 / 0";
    [ObservableProperty] private int _matchedCount;
    [ObservableProperty] private int _toleranceMatchedCount;
    [ObservableProperty] private int _discrepancyCount;
    [ObservableProperty] private string _internalGrossDisplay = "0.00";
    [ObservableProperty] private string _supplierGrossDisplay = "0.00";
    [ObservableProperty] private string _diffGrossDisplay = "0.00";
    [ObservableProperty] private bool _hasOutcome;
    [ObservableProperty] private bool _canConfirmLock;
    [ObservableProperty] private string _statusMessage = "请选择符合「标准采购开单」格式的供应商回传文件 (.xlsx)，系统将自动识别供应商与对账日期范围";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsNotBusy))] private bool _isBusy;

    public bool IsNotBusy => !IsBusy;

    public ReconciliationWorkbenchViewModel(
        ReconciliationService reconciliationService,
        SupplierManagementService supplierService,
        ISettingsRepository settingsRepository,
        IExportedFileOpener fileOpener)
    {
        _reconciliationService = reconciliationService;
        _supplierService = supplierService;
        _settingsRepository = settingsRepository;
        _fileOpener = fileOpener;

        WeakReferenceMessenger.Default.Register(this);
    }

    // P1-4：数据库恢复或全量清空后立刻清空旧对账会话引用，防止拿旧 Session/Item ID 串写数据库！
    public void Receive(DatabaseRestoredMessage message)
    {
        _currentOutcome = null;
        _allLineRows = [];
        DisplayedLines.Clear();
        SpecSummaries.Clear();
        HistorySessionItems.Clear();
        Warnings.Clear();
        HasOutcome = false;
        CanConfirmLock = false;
        SelectedHistorySession = null;
        SelectedHistoryItem = null;
        SupplierFilePath = string.Empty;
        EditResolutionNote = string.Empty;
        UnconfirmReason = string.Empty;
        CountSummaryText = "0 / 0";
        MatchedCount = 0;
        ToleranceMatchedCount = 0;
        DiscrepancyCount = 0;
        InternalGrossDisplay = "0.00";
        SupplierGrossDisplay = "0.00";
        DiffGrossDisplay = "0.00";
        StatusMessage = message.IsFullDataCleared
            ? "系统全部业务数据已清空，已重置对账工作台缓存。"
            : $"数据库已从备份 {message.BackupFileName} 恢复，已清空旧对账会话缓存。";

        TaskSafeRunner.FireAndForget(
            LoadAllAsync(),
            message.IsFullDataCleared ? "清空后重载对账工作台" : "恢复后重载对账工作台",
            err => StatusMessage = err);
    }

    partial void OnOnlyShowDiscrepanciesChanged(bool value) => ApplyLineFilter();
    partial void OnSpecFilterKeywordChanged(string value) => ApplyLineFilter();

    partial void OnSelectedHistorySessionChanged(ReconciliationSessionSummaryView? value)
    {
        HistorySessionItems.Clear();
        SelectedHistoryItem = null;
        EditResolutionNote = string.Empty;
        if (value is null) return;

        TaskSafeRunner.FireAndForget(LoadHistoryItemsAsync(value.SessionId), "加载历史对账明细", err => StatusMessage = err);
    }

    partial void OnSelectedHistoryItemChanged(ReconciliationItemHistoryView? value)
    {
        EditResolutionNote = value?.ResolutionNote ?? string.Empty;
    }

    [RelayCommand]
    public async Task LoadAllAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            string? tolStr = await _settingsRepository.GetAsync("tolerance_amount_scaled4");
            if (long.TryParse(tolStr, out long tolScaled) && tolScaled > 0)
            {
                _configuredTolerance = FinanceMath.RoundAmount(FinanceMath.FromScaled4(tolScaled));
                AllowCentTolerance = true;
                ToleranceCheckboxText = $"允许 ±{FinanceMath.FormatAmount2(_configuredTolerance)} 元三项尾差通过";
            }
            else
            {
                _configuredTolerance = 0m;
                AllowCentTolerance = false;
                ToleranceCheckboxText = "允许 ±0.01 元三项尾差通过";
            }

            long? prevSupId = SelectedSupplier?.Value;
            IReadOnlyList<SupplierWithAliases> suppliers = await _supplierService.GetAllAsync();
            SupplierOptions.Clear();
            foreach (SupplierWithAliases s in suppliers)
            {
                SupplierOptions.Add(new FilterOption<long>(s.SupplierId, s.CanonicalName));
            }

            SelectedSupplier = SupplierOptions.FirstOrDefault(o => o.Value == prevSupId) ?? SupplierOptions.FirstOrDefault();
            await RefreshHistoryAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task PickSupplierFileAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择供应商回传的交货明细（标准采购开单格式 .xlsx）",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            Multiselect = false
        };

        if (dialog.ShowDialog() != true) return;

        IsBusy = true;
        try
        {
            SupplierFilePath = dialog.FileName;
            StatusMessage = $"正在预检供应商对账文件：{Path.GetFileName(dialog.FileName)} ...";

            SupplierFileInspection inspection = await _reconciliationService.InspectSupplierFileAsync(dialog.FileName);
            Warnings.Clear();
            foreach (string w in inspection.Warnings)
            {
                Warnings.Add(w);
            }

            if (inspection.MatchedSupplierId.HasValue)
            {
                FilterOption<long>? matchedOpt = SupplierOptions.FirstOrDefault(o => o.Value == inspection.MatchedSupplierId.Value);
                if (matchedOpt is not null) SelectedSupplier = matchedOpt;
            }

            if (inspection.MinDocDate.HasValue) DateFrom = inspection.MinDocDate.Value.ToDateTime(TimeOnly.MinValue);
            if (inspection.MaxDocDate.HasValue) DateTo = inspection.MaxDocDate.Value.ToDateTime(TimeOnly.MinValue);

            StatusMessage =
                $"已解析供应商文件：{inspection.VoucherCount} 张采购开单（共 {inspection.TotalItemCount} 行），识别供应商「{inspection.DetectedSupplierRawName ?? "未知"}」，日期 {inspection.MinDocDate:yyyy-MM-dd} ~ {inspection.MaxDocDate:yyyy-MM-dd}。";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"解析供应商文件失败：{ex.Message}", "文件解析异常", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RunReconciliationAsync()
    {
        if (SelectedSupplier is null || !DateFrom.HasValue || !DateTo.HasValue || string.IsNullOrWhiteSpace(SupplierFilePath) || !File.Exists(SupplierFilePath))
        {
            MessageBox.Show("请完整选择对账供应商、起止日期及有效的供应商对账文件（标准采购开单格式）。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        IsBusy = true;
        try
        {
            decimal activeTolerance = _configuredTolerance > 0m ? _configuredTolerance : 0.01m;
            decimal tolerance = AllowCentTolerance ? activeTolerance : 0m;
            var req = new ReconciliationRunRequest(
                SupplierId: SelectedSupplier.Value,
                DateFrom: DateOnly.FromDateTime(DateFrom.Value),
                DateTo: DateOnly.FromDateTime(DateTo.Value),
                SupplierFilePath: SupplierFilePath,
                ToleranceAmount: tolerance,
                FilterByRefYearMonth: FilterByRefYearMonth);

            ReconciliationRunOutcome outcome = await _reconciliationService.RunReconciliationAsync(req);
            _currentOutcome = outcome;

            Warnings.Clear();
            foreach (string w in outcome.Warnings) Warnings.Add(w);

            _allLineRows = outcome.Result.Lines.Select(l => new ReconcileLineDisplayRow(l)).ToList();
            SpecFilterKeyword = string.Empty;
            ApplyLineFilter();

            SpecSummaries.Clear();
            foreach (ReconcileSpecSummary s in outcome.Result.SpecSummaries) SpecSummaries.Add(s);

            CountSummaryText = $"{outcome.Result.InternalCount} / {outcome.Result.SupplierCount}";
            MatchedCount = outcome.Result.MatchedCount;
            ToleranceMatchedCount = outcome.Result.ToleranceMatchedCount;
            DiscrepancyCount = outcome.Result.DiscrepancyCount;
            InternalGrossDisplay = FinanceMath.FormatAmount2(outcome.Result.InternalGrossTotal);
            SupplierGrossDisplay = FinanceMath.FormatAmount2(outcome.Result.SupplierGrossTotal);
            DiffGrossDisplay = FinanceMath.FormatAmount2(outcome.Result.DiffGrossTotal);
            HasOutcome = true;
            CanConfirmLock = outcome.Session.Status == ReconciliationSessionStatus.Draft;

            StatusMessage = $"对账完成（会话 {outcome.Session.SessionNo}）：一致 {MatchedCount}、尾差通过 {ToleranceMatchedCount}、差异 {DiscrepancyCount}、净差额 ¥{DiffGrossDisplay}。";
            await RefreshHistoryAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"执行对账失败：{ex.Message}", "对账异常", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ConfirmAndLockAsync()
    {
        if (_currentOutcome is null || !CanConfirmLock) return;

        MessageBoxResult confirm = MessageBox.Show(
            $"确认核销对账会话「{_currentOutcome.Session.SessionNo}」吗？\n\n• 匹配一致的 {_currentOutcome.Result.MatchedCount + _currentOutcome.Result.ToleranceMatchedCount} 条我方明细将被核销锁定；\n• 供应商标准采购开单表头的发票号将自动回写到对应我方单据；\n• 系统将在锁定前自动创建本地热备份。",
            "确认核销锁定",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        IsBusy = true;
        try
        {
            (int locked, int invoices) = await _reconciliationService.ConfirmAndLockSessionAsync(_currentOutcome);
            CanConfirmLock = false;
            StatusMessage = $"已确认核销：锁定匹配明细 {locked} 行，自动回写单据发票号 {invoices} 张。";
            await RefreshHistoryAsync();
            WeakReferenceMessenger.Default.Send(new MaterialPriceRulesChangedMessage());
        }
        catch (Exception ex)
        {
            MessageBox.Show($"核销锁定失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // P1-3：反核销并解锁已确认会话
    [RelayCommand]
    private async Task UnconfirmHistorySessionAsync()
    {
        if (SelectedHistorySession is null)
        {
            MessageBox.Show("请先在历史记录列表中选中一条状态为「已核销锁定」的对账会话。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (SelectedHistorySession.Status != ReconciliationSessionStatus.Confirmed)
        {
            MessageBox.Show("仅状态为「已核销锁定」的历史对账会话需要执行反核销解锁。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (string.IsNullOrWhiteSpace(UnconfirmReason))
        {
            MessageBox.Show("请先填写「反核销原因」（将记入财务审计日志）。", "必填校验", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            $"确定要反核销对账会话「{SelectedHistorySession.SessionNo}」吗？\n\n关联采购明细将被解除核销锁定，并写入审计日志。",
            "确认反核销解锁",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        IsBusy = true;
        try
        {
            long sessionId = SelectedHistorySession.SessionId;
            int unlocked = await _reconciliationService.UnconfirmAndUnlockSessionAsync(
                sessionId, SelectedHistorySession.SessionNo, UnconfirmReason);

            if (_currentOutcome is not null && _currentOutcome.Session.Id == sessionId)
            {
                _currentOutcome.Session.Status = ReconciliationSessionStatus.Draft;
                CanConfirmLock = true;
            }

            UnconfirmReason = string.Empty;
            StatusMessage = $"已反核销会话 {SelectedHistorySession.SessionNo}，解锁 {unlocked} 行明细。";
            await RefreshHistoryAsync();
            WeakReferenceMessenger.Default.Send(new MaterialPriceRulesChangedMessage());
        }
        catch (Exception ex)
        {
            MessageBox.Show($"反核销失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // P2-5：保存历史差异处理备注
    [RelayCommand]
    private async Task SaveResolutionNoteAsync()
    {
        if (SelectedHistoryItem is null || SelectedHistorySession is null)
        {
            MessageBox.Show("请先在下方历史明细表中选中一条记录。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await _reconciliationService.UpdateResolutionNoteAsync(SelectedHistoryItem.ItemId, EditResolutionNote);
        StatusMessage = $"已保存差异处理备注（明细 #{SelectedHistoryItem.ItemId}）。";
        await LoadHistoryItemsAsync(SelectedHistorySession.SessionId);
    }

    [RelayCommand]
    private async Task ExportReportAsync()
    {
        if (_currentOutcome is null) return;

        var dialog = new SaveFileDialog
        {
            Title = "导出供应商对账彩色差异报告 (.xlsx)",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = $"供应商对账报告_{_currentOutcome.SupplierName}_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx"
        };

        if (dialog.ShowDialog() != true) return;

        IsBusy = true;
        try
        {
            await _reconciliationService.Export4SheetReportAsync(dialog.FileName, _currentOutcome);
            ExportedFileActionResult action = await _fileOpener.HandleExportedFileAsync(dialog.FileName);
            StatusMessage = $"已导出多表彩色差异报告：{Path.GetFileName(dialog.FileName)}{action.StatusSuffix}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出失败：{ex.Message}", "导出异常", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void DrillDownSpec(ReconcileSpecSummary? summary)
    {
        if (summary is null) return;
        SpecFilterKeyword = summary.SpecDisplay == "(无规格)" ? summary.MaterialName : summary.SpecDisplay;
        OnlyShowDiscrepancies = false;
        SelectedTabIndex = 0;
    }

    private async Task LoadHistoryItemsAsync(long sessionId)
    {
        CancellationTokenSource? prev = _historyCts;
        var cts = new CancellationTokenSource();
        _historyCts = cts;
        prev?.Cancel();
        try
        {
            IReadOnlyList<ReconciliationItemHistoryView> items = await _reconciliationService.GetSessionItemsAsync(sessionId, cts.Token);
            if (!ReferenceEquals(_historyCts, cts) || cts.IsCancellationRequested)
            {
                return;
            }

            HistorySessionItems.Clear();
            foreach (ReconciliationItemHistoryView item in items)
            {
                HistorySessionItems.Add(item);
            }
        }
        catch (OperationCanceledException)
        {
            // 快速切换历史会话时忽略已过期请求
        }
        finally
        {
            if (ReferenceEquals(_historyCts, cts))
            {
                _historyCts = null;
            }
            cts.Dispose();
        }
    }

    [RelayCommand]
    private void ApplyLineFilter()
    {
        DisplayedLines.Clear();
        IEnumerable<ReconcileLineDisplayRow> query = _allLineRows;
        if (OnlyShowDiscrepancies) query = query.Where(r => r.IsDiscrepancy);

        if (!string.IsNullOrWhiteSpace(SpecFilterKeyword))
        {
            string kw = SpecFilterKeyword.Trim();
            query = query.Where(r =>
                r.Spec.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.MaterialName.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.DocNo.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.RefDocNo.Contains(kw, StringComparison.OrdinalIgnoreCase));
        }

        foreach (ReconcileLineDisplayRow row in query) DisplayedLines.Add(row);
    }

    private async Task RefreshHistoryAsync()
    {
        IReadOnlyList<ReconciliationSessionSummaryView> history = await _reconciliationService.GetRecentSessionsAsync(50);
        RecentSessions.Clear();
        foreach (ReconciliationSessionSummaryView h in history) RecentSessions.Add(h);
    }
}
