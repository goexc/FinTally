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
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Application.Services;
using FinTally.Domain.Engines;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;
using Microsoft.Win32;
using Serilog;

namespace FinTally.App.ViewModels;

public sealed partial class UnresolvedSupplierResolutionRow : ObservableObject
{
    public string RawAliasName { get; }
    public int RowCount { get; }
    public IReadOnlyList<FilterOption<long?>> TargetOptions { get; }

    [ObservableProperty] private FilterOption<long?> _selectedTarget;

    public UnresolvedSupplierResolutionRow(
        UnresolvedSupplierItem item,
        IReadOnlyList<FilterOption<long?>> targetOptions)
    {
        RawAliasName = item.RawAliasName;
        RowCount = item.RowCount;
        TargetOptions = targetOptions;

        _selectedTarget = item.SuggestedSupplierId.HasValue
            ? targetOptions.FirstOrDefault(o => o.Value == item.SuggestedSupplierId.Value) ?? targetOptions[0]
            : targetOptions[0];
    }

    public SupplierResolutionChoice ToChoice() => SelectedTarget.Value.HasValue
        ? new SupplierResolutionChoice(RawAliasName, SelectedTarget.Value.Value, null)
        : new SupplierResolutionChoice(RawAliasName, null, RawAliasName);
}

public sealed partial class MaterialImportPreviewViewModel : ObservableObject
{
    private readonly MaterialImportService _materialImportService;
    private readonly IImportIssuesExporter _issuesExporter;
    private readonly IExportedFileOpener _fileOpener;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HeaderSummary))] [NotifyPropertyChangedFor(nameof(ShowDuplicateBanner))] [NotifyPropertyChangedFor(nameof(DuplicateBannerText))] [NotifyPropertyChangedFor(nameof(CanCommit))] [NotifyPropertyChangedFor(nameof(HasRangeConflicts))] private MaterialImportPreview _preview;

    [ObservableProperty] private bool _stripSlashChineseSuffix;
    [ObservableProperty] private bool _updateExistingPendingPrices = true;
    [ObservableProperty] private string _rowFilter = "ALL";
    [ObservableProperty] private string _actionNote = string.Empty;

    public ObservableCollection<UnresolvedSupplierResolutionRow> SupplierResolutions { get; } = [];
    public ObservableCollection<DateRangeConflict> RangeConflicts { get; } = [];
    public ObservableCollection<string> Warnings { get; } = [];
    public ObservableCollection<ParsedMaterialPriceRow> Rows { get; } = [];

    public bool HasUnresolvedSuppliers => SupplierResolutions.Count > 0;
    public bool HasRangeConflicts => RangeConflicts.Count > 0;
    public bool ShowDuplicateBanner => Preview.IsExactFileDuplicate;
    public bool CanCommit => Preview.CanCommit;

    public string HeaderSummary =>
        $"文件：{Preview.FileName}  |  总行：{Preview.TotalCount}  |  有效：{Preview.ValidActiveCount}  |  智能补价更新：{Preview.PendingPriceUpdateCount}  |  作废：{Preview.VoidedCount}  |  待批价：{Preview.PendingPriceCount}  |  冲突：{Preview.RangeCheckReport.Conflicts.Count}";

    public string DuplicateBannerText => Preview.IsExactFileDuplicate
        ? $"【文件级防重拦截】该物料表已于 {Preview.DuplicateImportedAt} 在批次 {Preview.DuplicateBatchNo} 导入过。"
        : string.Empty;

    public MaterialImportPreviewViewModel(
        MaterialImportPreview preview,
        IReadOnlyList<SupplierWithAliases> existingSuppliers,
        MaterialImportService materialImportService,
        IImportIssuesExporter issuesExporter,
        IExportedFileOpener fileOpener)
    {
        _preview = preview;
        _materialImportService = materialImportService;
        _issuesExporter = issuesExporter;
        _fileOpener = fileOpener;

        var options = new List<FilterOption<long?>> { new(null, "新建为独立供应商") };
        foreach (SupplierWithAliases sup in existingSuppliers)
        {
            options.Add(new FilterOption<long?>(sup.SupplierId, $"绑定简称至 → {sup.CanonicalName}"));
        }

        foreach (UnresolvedSupplierItem unresolved in preview.UnresolvedSuppliers)
        {
            SupplierResolutions.Add(new UnresolvedSupplierResolutionRow(unresolved, options));
        }

        ApplyPreviewData(preview);
    }

    partial void OnRowFilterChanged(string value) => ReloadFilteredRows();

    // P2-6：实时按当前简称映射/剥离后缀/智能补价选项重扫区间冲突！
    [RelayCommand]
    private async Task RevalidateAsync()
    {
        MaterialImportPreview updated = await _materialImportService.PreviewImportAsync(
            Preview.FilePath,
            BuildSupplierResolutions(),
            StripSlashChineseSuffix,
            UpdateExistingPendingPrices);

        Preview = updated;
        ApplyPreviewData(updated);
        ActionNote = $"已于 {DateTime.Now:HH:mm:ss} 重新执行扫描线区间冲突检测（冲突 {updated.RangeCheckReport.Conflicts.Count} 处，补价更新 {updated.PendingPriceUpdateCount} 条）。";
    }

    [RelayCommand]
    private async Task ExportIssuesAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出物料预检异常与区间冲突清单 (.xlsx)",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = $"物料导入异常冲突清单_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx"
        };

        if (dialog.ShowDialog() != true) return;
        await _issuesExporter.ExportMaterialIssuesAsync(dialog.FileName, Preview);
        ExportedFileActionResult action = await _fileOpener.HandleExportedFileAsync(dialog.FileName);
        ActionNote = $"已导出预检问题清单：{Path.GetFileName(dialog.FileName)}{action.StatusSuffix}";
    }

    private void ApplyPreviewData(MaterialImportPreview data)
    {
        RangeConflicts.Clear();
        foreach (DateRangeConflict c in data.RangeCheckReport.Conflicts)
        {
            RangeConflicts.Add(c);
        }

        Warnings.Clear();
        foreach (string w in data.Warnings)
        {
            Warnings.Add(w);
        }

        foreach (DateRangeGapWarning gap in data.RangeCheckReport.GapWarnings)
        {
            Warnings.Add($"[区间断档提示] {gap.SupplierDisplay} / {gap.SpecDisplay}：{gap.Message}");
        }

        OnPropertyChanged(nameof(HasRangeConflicts));
        OnPropertyChanged(nameof(CanCommit));
        ReloadFilteredRows();
    }

    private void ReloadFilteredRows()
    {
        Rows.Clear();
        IEnumerable<ParsedMaterialPriceRow> query = RowFilter switch
        {
            "ERROR" => Preview.Rows.Where(r => !string.IsNullOrWhiteSpace(r.ValidationError)),
            "VOIDED" => Preview.Rows.Where(r => r.IsVoided),
            "PENDING_PRICE" => Preview.Rows.Where(r => !r.IsVoided && !r.UnitPrice.HasValue),
            "UPSERT" => Preview.Rows.Where(r => Preview.PendingPriceUpdatesByRowNo?.ContainsKey(r.SourceRowNo) == true),
            _ => Preview.Rows
        };

        foreach (ParsedMaterialPriceRow r in query)
        {
            Rows.Add(r);
        }
    }

    public IReadOnlyDictionary<string, SupplierResolutionChoice> BuildSupplierResolutions() =>
        SupplierResolutions.ToDictionary(r => r.RawAliasName, r => r.ToChoice(), StringComparer.OrdinalIgnoreCase);
}

public sealed partial class MaterialManagementViewModel : ObservableObject, IRecipient<DatabaseRestoredMessage>
{
    private readonly MaterialImportService _materialImportService;
    private readonly SupplierManagementService _supplierService;
    private readonly PurchaseQueryExportService _exportService;
    private readonly IImportIssuesExporter _issuesExporter;
    private readonly IMaterialPriceTrendWindowManager _trendWindowManager;
    private readonly IExportedFileOpener _fileOpener;
    private CancellationTokenSource? _queryCts;
    private int _suppressAutoQueryDepth;
    private bool _isQueryRunning;
    private bool _hasPendingAutoQuery;

    public ObservableCollection<FilterOption<long?>> SupplierFilterOptions { get; } = [];
    public ObservableCollection<MaterialPriceRuleView> PriceRules { get; } = [];
    public ObservableCollection<SupplierWithAliases> Suppliers { get; } = [];
    public ObservableCollection<string> SelectedSupplierAliases { get; } = [];
    public ObservableCollection<FilterOption<PricingMode>> PricingModeOptions { get; } = [];

    [ObservableProperty] private FilterOption<long?>? _selectedSupplierFilter;
    [ObservableProperty] private string _keyword = string.Empty;
    [ObservableProperty] private bool _includeVoided;

    // P1-1：选中价格规则行快捷编辑字段
    [ObservableProperty] private MaterialPriceRuleView? _selectedRule;
    [ObservableProperty] private FilterOption<PricingMode>? _editPricingMode;
    [ObservableProperty] private string _editDrawingWeightText = string.Empty;
    [ObservableProperty] private string _editUnitPriceText = string.Empty;
    [ObservableProperty] private string _editTaxRateText = string.Empty;
    [ObservableProperty] private DateTime? _editEffFrom;
    [ObservableProperty] private DateTime? _editEffTo;
    [ObservableProperty] private string _editPriceRemark = string.Empty;

    // 供应商别名与合并 (P1-2)
    [ObservableProperty] private SupplierWithAliases? _selectedSupplierForAlias;
    [ObservableProperty] private SupplierWithAliases? _sourceSupplierToMerge;
    [ObservableProperty] private string _newSupplierCanonicalName = string.Empty;
    [ObservableProperty] private string _newAliasName = string.Empty;
    [ObservableProperty] private string? _selectedAliasToRemove;

    [ObservableProperty] private string _statusMessage = "就绪：支持物料导入、单价补录编辑、作废/删除及供应商简称与重复合并";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsNotBusy))] [NotifyPropertyChangedFor(nameof(IsAutoQuerySuppressed))] private bool _isBusy;

    public bool IsNotBusy => !IsBusy;
    public bool IsAutoQuerySuppressed => IsBusy || _suppressAutoQueryDepth > 0;

    public MaterialManagementViewModel(
        MaterialImportService materialImportService,
        SupplierManagementService supplierService,
        PurchaseQueryExportService exportService,
        IImportIssuesExporter issuesExporter,
        IMaterialPriceTrendWindowManager trendWindowManager,
        IExportedFileOpener fileOpener)
    {
        _materialImportService = materialImportService;
        _supplierService = supplierService;
        _exportService = exportService;
        _issuesExporter = issuesExporter;
        _trendWindowManager = trendWindowManager;
        _fileOpener = fileOpener;

        PricingModeOptions.Add(new FilterOption<PricingMode>(PricingMode.WeightCappedKg, "公斤封顶计价"));
        PricingModeOptions.Add(new FilterOption<PricingMode>(PricingMode.FixedUnitPrice, "按件固定含税价"));
        EditPricingMode = PricingModeOptions[0];

        WeakReferenceMessenger.Default.Register(this);
    }

    public void Receive(DatabaseRestoredMessage message)
    {
        CancelActiveQuery();
        SelectedRule = null;
        SourceSupplierToMerge = null;
        SelectedAliasToRemove = null;
        TaskSafeRunner.FireAndForget(
            LoadAllAsync(),
            message.IsFullDataCleared ? "清空后重载物料与供应商数据" : "恢复后重载物料与供应商数据",
            err => StatusMessage = err);
    }

    partial void OnSelectedRuleChanged(MaterialPriceRuleView? value)
    {
        if (value is null)
        {
            EditDrawingWeightText = string.Empty;
            EditUnitPriceText = string.Empty;
            EditTaxRateText = string.Empty;
            EditEffFrom = null;
            EditEffTo = null;
            EditPriceRemark = string.Empty;
            return;
        }

        EditPricingMode = PricingModeOptions.FirstOrDefault(o => o.Value == value.PricingMode) ?? PricingModeOptions[0];
        EditDrawingWeightText = FinanceMath.FormatMetric(value.DrawingWeight);
        EditUnitPriceText = value.UnitPrice.HasValue ? FinanceMath.FormatMetric(value.UnitPrice.Value) : string.Empty;
        EditTaxRateText = $"{FinanceMath.FormatExact(value.TaxRate * 100m)}%";
        EditEffFrom = value.EffectiveFrom.ToDateTime(TimeOnly.MinValue);
        EditEffTo = value.EffectiveTo.ToDateTime(TimeOnly.MinValue);
        EditPriceRemark = value.PriceRemark ?? string.Empty;

        // 静默通知已打开的未锁定价格走势窗跟随切换至当前物料（不抢占主表焦点）
        _trendWindowManager.NotifyMainTableMaterialSelected(value.MaterialId);
    }

    [RelayCommand]
    private void OpenPriceTrend()
    {
        _trendWindowManager.OpenOrFocusMaterial(SelectedRule?.MaterialId);
    }

    partial void OnSelectedSupplierForAliasChanged(SupplierWithAliases? value)
    {
        SelectedSupplierAliases.Clear();
        if (value is null) return;
        foreach (string alias in value.Aliases)
        {
            SelectedSupplierAliases.Add(alias);
        }
    }

    [RelayCommand]
    public async Task LoadAllAsync()
    {
        if (IsBusy) return;
        CancelActiveQuery();
        IsBusy = true;
        try
        {
            await RefreshSuppliersAsync();
            await QueryRulesInternalAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task QueryRulesAsync()
    {
        if (_isQueryRunning)
        {
            _hasPendingAutoQuery = true;
            CancelActiveQuery();
            return;
        }

        if (IsBusy) return;

        _isQueryRunning = true;
        try
        {
            do
            {
                _hasPendingAutoQuery = false;
                using var queryCts = new CancellationTokenSource();
                _queryCts = queryCts;
                try
                {
                    await QueryRulesInternalAsync(queryCts.Token);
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
                    Log.Error(ex, "物料价格规则查询失败");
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
        }
    }

    [RelayCommand]
    private async Task SaveRuleEditAsync()
    {
        if (SelectedRule is null)
        {
            MessageBox.Show("请先在表格中选中一条物料价格规则。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!decimal.TryParse(EditDrawingWeightText.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out decimal drawW) || drawW < 0m)
        {
            MessageBox.Show("请输入有效的非负图纸重量（kg，请使用小数点而非逗号）。", "校验失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        decimal? unitPrice = null;
        if (!string.IsNullOrWhiteSpace(EditUnitPriceText))
        {
            if (!decimal.TryParse(EditUnitPriceText.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out decimal parsedP) || parsedP < 0m)
            {
                MessageBox.Show("批准含税单价格式无效（请使用小数点而非逗号）。", "校验失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            unitPrice = parsedP;
        }

        if (!FinanceMath.TryParseTaxRate(EditTaxRateText, out decimal taxRate))
        {
            MessageBox.Show("税率格式无效（请输入如 13% 或 0.13）。", "校验失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!EditEffFrom.HasValue || !EditEffTo.HasValue)
        {
            MessageBox.Show("请填写完整的起始日期与终止日期。", "校验失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsBusy = true;
        try
        {
            var req = new MaterialPriceRuleUpdateRequest(
                RuleId: SelectedRule.RuleId,
                PricingMode: EditPricingMode?.Value ?? PricingMode.WeightCappedKg,
                DrawingWeight: drawW,
                UnitPrice: unitPrice,
                TaxRate: taxRate,
                EffectiveFrom: DateOnly.FromDateTime(EditEffFrom.Value),
                EffectiveTo: DateOnly.FromDateTime(EditEffTo.Value),
                PriceRemark: string.IsNullOrWhiteSpace(EditPriceRemark) ? null : EditPriceRemark.Trim());

            long editedMaterialId = SelectedRule.MaterialId;
            await _materialImportService.UpdatePriceRuleAsync(req);
            StatusMessage = AppEditionPolicy.IsModuleEnabled("accounting")
                ? $"已更新规则 #{SelectedRule.RuleId}（{SelectedRule.SpecCode}），可前往财务核算中心执行重算。"
                : $"已更新规则 #{SelectedRule.RuleId}（{SelectedRule.SpecCode}）。";
            await QueryRulesInternalAsync();
            WeakReferenceMessenger.Default.Send(new MaterialPriceRulesChangedMessage(editedMaterialId));
        }
        catch (Exception ex)
        {
            MessageBox.Show($"保存修改失败：{ex.Message}", "保存失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ToggleRuleVoidedAsync()
    {
        if (SelectedRule is null) return;
        bool nextState = !SelectedRule.IsVoided;
        string actionName = nextState ? "作废" : "恢复生效";

        IsBusy = true;
        try
        {
            long voidedMaterialId = SelectedRule.MaterialId;
            await _materialImportService.SetRuleVoidedAsync(SelectedRule.RuleId, nextState);
            StatusMessage = $"已将规则 #{SelectedRule.RuleId}（{SelectedRule.SpecCode}）{actionName}。";
            await QueryRulesInternalAsync();
            WeakReferenceMessenger.Default.Send(new MaterialPriceRulesChangedMessage(voidedMaterialId));
        }
        catch (Exception ex)
        {
            MessageBox.Show($"{actionName}失败：{ex.Message}", "操作失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedRuleAsync()
    {
        if (SelectedRule is null) return;
        MessageBoxResult confirm = MessageBox.Show(
            $"确定删除价格规则 #{SelectedRule.RuleId}（{SelectedRule.SupplierName} / {SelectedRule.SpecCode}）吗？\n\n仅未参与历史核算的规则允许删除。",
            "确认删除规则",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        IsBusy = true;
        try
        {
            long deletedMaterialId = SelectedRule.MaterialId;
            await _materialImportService.DeleteRuleAsync(SelectedRule.RuleId);
            StatusMessage = $"已删除规则 #{SelectedRule.RuleId}。";
            await QueryRulesInternalAsync();
            WeakReferenceMessenger.Default.Send(new MaterialPriceRulesChangedMessage(deletedMaterialId));
        }
        catch (Exception ex)
        {
            MessageBox.Show($"删除失败：{ex.Message}", "删除失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ImportMaterialFileAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择财务物料主数据与价格区间表 (.xlsx)",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            Multiselect = false
        };

        if (dialog.ShowDialog() != true) return;

        IsBusy = true;
        try
        {
            StatusMessage = $"正在解析物料表并执行区间重叠扫描：{Path.GetFileName(dialog.FileName)} ...";
            IReadOnlyList<SupplierWithAliases> existingSuppliers = await _supplierService.GetAllAsync();
            MaterialImportPreview preview = await _materialImportService.PreviewImportAsync(dialog.FileName);
            IsBusy = false;

            var previewVm = new MaterialImportPreviewViewModel(preview, existingSuppliers, _materialImportService, _issuesExporter, _fileOpener);
            var previewWin = new MaterialImportPreviewWindow(previewVm)
            {
                Owner = System.Windows.Application.Current.MainWindow
            };

            if (previewWin.ShowDialog() != true)
            {
                StatusMessage = "已取消物料价格表导入。";
                return;
            }

            IsBusy = true;
            StatusMessage = "正在执行导入前热备份并单事务原子写入物料价格区间...";
            IReadOnlyDictionary<string, SupplierResolutionChoice> resolutions = previewVm.BuildSupplierResolutions();
            MaterialImportCommitResult result = await _materialImportService.CommitImportAsync(
                preview, resolutions, previewVm.StripSlashChineseSuffix, previewVm.UpdateExistingPendingPrices);

            StatusMessage = $"物料表导入成功（批次 {result.BatchNo}）：新增 {result.InsertedRules} 条、补价更新 {result.UpdatedPendingRules} 条（作废 {result.VoidedRecorded} 条、待批价 {result.PendingPriceCount} 条）。";
            await RefreshSuppliersAsync();
            await QueryRulesInternalAsync();
            WeakReferenceMessenger.Default.Send(new MaterialPriceRulesChangedMessage());
        }
        catch (Exception ex)
        {
            MessageBox.Show($"物料导入失败：{ex.Message}", "物料导入异常", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusMessage = $"物料导入失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExportMaterialTemplateAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出标准物料价格表模板 (.xlsx)",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = "物料价格表_标准导入模板.xlsx"
        };

        if (dialog.ShowDialog() != true) return;
        await _exportService.ExportMaterialTemplateAsync(dialog.FileName);
        ExportedFileActionResult action = await _fileOpener.HandleExportedFileAsync(dialog.FileName);
        StatusMessage = $"已生成标准物料表模板（含税率与计价方式列）：{Path.GetFileName(dialog.FileName)}{action.StatusSuffix}";
    }

    [RelayCommand]
    private async Task AddSupplierAsync()
    {
        if (string.IsNullOrWhiteSpace(NewSupplierCanonicalName))
        {
            MessageBox.Show("请输入供应商工商全称。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            await _supplierService.CreateSupplierAsync(NewSupplierCanonicalName.Trim());
            NewSupplierCanonicalName = string.Empty;
            await RefreshSuppliersAsync();
            StatusMessage = "已新增供应商档案。";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"新增失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task BindAliasAsync()
    {
        if (SelectedSupplierForAlias is null || string.IsNullOrWhiteSpace(NewAliasName))
        {
            MessageBox.Show("请先选择左侧目标供应商全称，并输入要绑定的简称。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            long supId = SelectedSupplierForAlias.SupplierId;
            await _supplierService.BindAliasAsync(supId, SelectedSupplierForAlias.CanonicalName, NewAliasName.Trim());
            NewAliasName = string.Empty;
            await RefreshSuppliersAsync(supId);
            StatusMessage = "已绑定供应商简称别名。";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"绑定失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task RemoveAliasAsync()
    {
        if (SelectedSupplierForAlias is null || string.IsNullOrWhiteSpace(SelectedAliasToRemove)) return;

        long supId = SelectedSupplierForAlias.SupplierId;
        await _supplierService.RemoveAliasAsync(supId, SelectedSupplierForAlias.CanonicalName, SelectedAliasToRemove);
        await RefreshSuppliersAsync(supId);
        StatusMessage = "已解除选中的供应商简称映射。";
    }

    // P1-2：合并重复供应商（自动迁移价格规则、单据与对账，并将源名称转为简称别名）
    [RelayCommand]
    private async Task MergeSuppliersAsync()
    {
        if (SourceSupplierToMerge is null || SelectedSupplierForAlias is null)
        {
            MessageBox.Show("请在左侧选中【目标保留全称】，并在右侧下拉框选择【待合并冗余供应商】。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (SourceSupplierToMerge.SupplierId == SelectedSupplierForAlias.SupplierId)
        {
            MessageBox.Show("源供应商与目标供应商不能相同。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            $"确定将重复供应商「{SourceSupplierToMerge.CanonicalName}」合并入「{SelectedSupplierForAlias.CanonicalName}」吗？\n\n• 全部物料价格规则、采购开单与对账会话将迁移到目标供应商；\n• 「{SourceSupplierToMerge.CanonicalName}」会自动保留为目标供应商的简称别名；\n• 合并前将自动校验价格区间无冲突并创建热备份。",
            "确认合并重复供应商",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        IsBusy = true;
        try
        {
            long targetId = SelectedSupplierForAlias.SupplierId;
            await _supplierService.MergeSuppliersAsync(SourceSupplierToMerge.SupplierId, targetId);
            StatusMessage = $"供应商合并成功：已归并至「{SelectedSupplierForAlias.CanonicalName}」。";
            await RefreshSuppliersAsync(targetId);
            await QueryRulesInternalAsync();
            WeakReferenceMessenger.Default.Send(new MaterialPriceRulesChangedMessage());
        }
        catch (Exception ex)
        {
            MessageBox.Show($"合并失败：{ex.Message}", "合并异常", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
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

    private async Task RefreshSuppliersAsync(long? reselectSupplierId = null)
    {
        using (SuppressAutoQuery())
        {
            long? prevFilterId = SelectedSupplierFilter?.Value;
            long? targetAliasSupId = reselectSupplierId ?? SelectedSupplierForAlias?.SupplierId;

            IReadOnlyList<SupplierWithAliases> list = await _supplierService.GetAllAsync();

            Suppliers.Clear();
            SupplierFilterOptions.Clear();
            SupplierFilterOptions.Add(new FilterOption<long?>(null, "全部供应商"));

            foreach (SupplierWithAliases s in list)
            {
                Suppliers.Add(s);
                SupplierFilterOptions.Add(new FilterOption<long?>(s.SupplierId, s.CanonicalName));
            }

            SelectedSupplierFilter = SupplierFilterOptions.FirstOrDefault(o => o.Value == prevFilterId) ?? SupplierFilterOptions[0];
            SelectedSupplierForAlias = Suppliers.FirstOrDefault(s => s.SupplierId == targetAliasSupId) ?? Suppliers.FirstOrDefault();
        }
    }

    private async Task QueryRulesInternalAsync(CancellationToken ct = default)
    {
        IReadOnlyList<MaterialPriceRuleView> rules = await _materialImportService.QueryRulesAsync(
            supplierId: SelectedSupplierFilter?.Value,
            keyword: string.IsNullOrWhiteSpace(Keyword) ? null : Keyword.Trim(),
            includeVoided: IncludeVoided,
            ct: ct);
        ct.ThrowIfCancellationRequested();

        PriceRules.Clear();
        foreach (MaterialPriceRuleView r in rules)
        {
            PriceRules.Add(r);
        }

        StatusMessage = $"已加载 {rules.Count} 条物料价格有效区间规则";
    }
}
