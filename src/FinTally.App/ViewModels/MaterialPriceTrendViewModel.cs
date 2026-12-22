using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using FinTally.App.Controls;
using FinTally.App.Helpers;
using FinTally.Application.Models;
using FinTally.Application.Services;
using FinTally.Domain.Engines;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.App.ViewModels;

public sealed partial class SupplierTrendLegendItem : ObservableObject
{
    private readonly Action _onVisibilityChanged;

    public long SupplierId { get; }
    public string SupplierName { get; }
    public Brush ColorBrush { get; }
    public int ActiveSegmentCount { get; }
    public int SettlementPointCount { get; }
    public string SummaryTooltip { get; }

    [ObservableProperty] private bool _isVisible;

    public SupplierTrendLegendItem(
        long supplierId,
        string supplierName,
        int colorIndex,
        int activeSegmentCount,
        int settlementPointCount,
        bool isVisible,
        Action onVisibilityChanged)
    {
        SupplierId = supplierId;
        SupplierName = supplierName;
        ColorBrush = PriceTrendColorPalette.GetFrozenBrush(colorIndex);
        ActiveSegmentCount = activeSegmentCount;
        SettlementPointCount = settlementPointCount;
        _isVisible = isVisible;
        _onVisibilityChanged = onVisibilityChanged;
        SummaryTooltip = $"{supplierName}：有效区间 {activeSegmentCount} 段，结算散点 {settlementPointCount} 笔（点击切换显示/隐藏，悬停高亮）";
    }

    partial void OnIsVisibleChanged(bool value) => _onVisibilityChanged();
}

public sealed record PriceTrendRuleGridRow(
    long RuleId,
    long SupplierId,
    string SupplierName,
    PricingMode PricingMode,
    string PricingModeDisplay,
    decimal DrawingWeight,
    decimal? UnitPrice,
    string UnitPriceDisplay,
    string BaselineUnitGrossDisplay,
    string BaselineUnitNetDisplay,
    decimal TaxRate,
    DateOnly EffectiveFrom,
    DateOnly EffectiveTo,
    string EffectiveToDisplay,
    bool IsVoided,
    string? PriceRemark);

public sealed record PriceTrendSettlementGridRow(
    long PurchaseItemId,
    long SupplierId,
    string SupplierName,
    string DocNo,
    DateOnly DocDate,
    string RefDocNo,
    long PriceRuleId,
    string PricingModeDisplay,
    decimal Quantity,
    decimal? DeliveryWeight,
    decimal AppliedDrawingWeight,
    decimal? UnitWeightDeviation,
    decimal AppliedUnitPrice,
    string ComputedUnitPriceExact,
    string UnitNetPriceDisplay,
    decimal AppliedTaxRate,
    decimal GrossAmount,
    string DeviationKindDisplay,
    bool IsLocked);

public sealed partial class MaterialPriceTrendViewModel
    : ObservableObject,
      IRecipient<DatabaseRestoredMessage>,
      IRecipient<MaterialPriceRulesChangedMessage>,
      IDisposable
{
    private readonly MaterialPriceTrendService _trendService;
    private readonly HashSet<long> _hiddenSupplierIds = [];
    private List<MaterialCatalogItem> _allMaterials = [];
    private MaterialPriceTrendDataset? _currentDataset;
    private CancellationTokenSource? _loadCts;
    private bool _suppressMaterialSelectionReload;
    private int _suppressCustomDateAutoApplyDepth;
    private bool _disposed;

    public ObservableCollection<MaterialCatalogItem> FilteredMaterials { get; } = [];
    public ObservableCollection<FilterOption<PriceTrendMetric>> MetricOptions { get; } = [];
    public ObservableCollection<FilterOption<string>> TimePresetOptions { get; } = [];
    public ObservableCollection<SupplierTrendLegendItem> SupplierLegends { get; } = [];
    public ObservableCollection<PriceTrendRuleGridRow> RuleRows { get; } = [];
    public ObservableCollection<PriceTrendSettlementGridRow> SettlementRows { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinButtonText))]
    [NotifyPropertyChangedFor(nameof(PinHintText))]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    private bool _isPinned;

    [ObservableProperty] private string _materialSearchText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    [NotifyPropertyChangedFor(nameof(MaterialHeaderText))]
    [NotifyPropertyChangedFor(nameof(MaterialSubHeaderText))]
    private MaterialCatalogItem? _selectedMaterial;

    [ObservableProperty] private FilterOption<PriceTrendMetric>? _selectedMetricOption;
    [ObservableProperty] private FilterOption<string>? _selectedTimePresetOption;
    [ObservableProperty] private DateTime? _customFromDate;
    [ObservableProperty] private DateTime? _customToDate;
    [ObservableProperty] private bool _isCustomTimeRange;
    [ObservableProperty] private bool _includeVoided;
    [ObservableProperty] private bool _includeSettlementScatter = true;

    [ObservableProperty] private MaterialPriceTrendModel? _trendModel;
    [ObservableProperty] private IReadOnlySet<long>? _hiddenSupplierIdsSnapshot;
    [ObservableProperty] private long? _highlightedSupplierId;
    [ObservableProperty] private long? _selectedRuleId;
    [ObservableProperty] private long? _selectedPurchaseItemId;
    [ObservableProperty] private PriceTrendRuleGridRow? _selectedRuleRow;
    [ObservableProperty] private PriceTrendSettlementGridRow? _selectedSettlementRow;
    [ObservableProperty] private int _activeDetailTabIndex;

    // 4 个顶部 KPI 摘要卡
    [ObservableProperty] private string _kpiCurrentLowestValue = "-";
    [ObservableProperty] private string _kpiCurrentLowestCaption = "暂无有效报价";
    [ObservableProperty] private string _kpiPriceRangeValue = "-";
    [ObservableProperty] private string _kpiPriceRangeCaption = "窗口内无价格区间";
    [ObservableProperty] private string _kpiLatestChangeValue = "无调价记录";
    [ObservableProperty] private string _kpiLatestChangeCaption = "按相邻区间的阶跃统计";
    [ObservableProperty] private string _kpiCoverageValue = "-";
    [ObservableProperty] private string _kpiCoverageCaption = "包含断档、待批与实算散点";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAdvisoryBanner))]
    private string _advisoryBannerText = string.Empty;

    [ObservableProperty] private string _rulesTabHeader = "价格区间规则明细 (0)";
    [ObservableProperty] private string _settlementsTabHeader = "历史实际采购结算明细 (0)";
    [ObservableProperty] private string _statusMessage = "就绪";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsNotBusy))] [NotifyPropertyChangedFor(nameof(IsCustomDateAutoApplySuppressed))] private bool _isBusy;

    public bool IsNotBusy => !IsBusy;
    public bool IsCustomDateAutoApplySuppressed => IsBusy || _suppressCustomDateAutoApplyDepth > 0;
    public bool HasAdvisoryBanner => !string.IsNullOrWhiteSpace(AdvisoryBannerText);
    public long? CurrentMaterialId => SelectedMaterial?.MaterialId ?? _currentDataset?.Material.MaterialId;

    public string PinButtonText => IsPinned ? "📌 已锁定当前物料" : "🔓 跟随主表切换";

    public string PinHintText => IsPinned
        ? "已锁定：点击主表其他物料不再切换本窗，可从主表再开第 2 个走势窗双料并排对比"
        : "跟随中：在主表点击不同物料时，本窗口将自动同步刷新（不抢占焦点）";

    public string WindowTitle
    {
        get
        {
            string pinPrefix = IsPinned ? "[已锁定] " : string.Empty;
            if (SelectedMaterial is null)
            {
                return $"{pinPrefix}物料价格走势分析 · FinTally";
            }

            return $"{pinPrefix}物料价格走势 · {SelectedMaterial.SpecCode} ({SelectedMaterial.MaterialName})";
        }
    }

    public string MaterialHeaderText => SelectedMaterial is null
        ? "请选择物料"
        : $"{SelectedMaterial.SpecCode}  ·  {SelectedMaterial.MaterialName}";

    public string MaterialSubHeaderText => SelectedMaterial is null
        ? "支持多供应商阶梯报价对比、跨计价方式折算与历史结算单件价散点叠加"
        : $"计量单位：{SelectedMaterial.Unit}  |  有效供应商：{SelectedMaterial.SupplierCount} 家  |  有效规则：{SelectedMaterial.ActiveRuleCount} 条";

    public MaterialPriceTrendViewModel(MaterialPriceTrendService trendService)
    {
        _trendService = trendService;

        MetricOptions.Add(new FilterOption<PriceTrendMetric>(PriceTrendMetric.UnitGrossPrice, PriceTrendMetric.UnitGrossPrice.ToDisplayText()));
        MetricOptions.Add(new FilterOption<PriceTrendMetric>(PriceTrendMetric.UnitNetPrice, PriceTrendMetric.UnitNetPrice.ToDisplayText()));
        MetricOptions.Add(new FilterOption<PriceTrendMetric>(PriceTrendMetric.RawKgGrossPrice, PriceTrendMetric.RawKgGrossPrice.ToDisplayText()));
        _selectedMetricOption = MetricOptions[0];

        TimePresetOptions.Add(new FilterOption<string>("ALL", "全部有效区间"));
        TimePresetOptions.Add(new FilterOption<string>("1Y", "近 1 年"));
        TimePresetOptions.Add(new FilterOption<string>("2Y", "近 2 年"));
        TimePresetOptions.Add(new FilterOption<string>("YTD", "今年以来"));
        TimePresetOptions.Add(new FilterOption<string>("CUSTOM", "自定义时间窗"));
        _selectedTimePresetOption = TimePresetOptions[0];

        WeakReferenceMessenger.Default.Register<DatabaseRestoredMessage>(this);
        WeakReferenceMessenger.Default.Register<MaterialPriceRulesChangedMessage>(this);
    }

    public void Receive(DatabaseRestoredMessage message)
    {
        if (_disposed) return;
        long? prevId = CurrentMaterialId;
        string? prevSpec = SelectedMaterial?.SpecCode;
        TaskSafeRunner.FireAndForget(
            ReloadCatalogAndMaterialAsync(prevId, prevSpec),
            "恢复后重载物料价格走势",
            err => StatusMessage = err);
    }

    public void Receive(MaterialPriceRulesChangedMessage message)
    {
        if (_disposed) return;
        long? curId = CurrentMaterialId;
        if (message.MaterialId.HasValue && curId.HasValue && message.MaterialId.Value != curId.Value)
        {
            // 其他物料变动仅刷新目录统计，若未锁定且恰好是当前物料则重载
            TaskSafeRunner.FireAndForget(
                ReloadCatalogAndMaterialAsync(curId, SelectedMaterial?.SpecCode),
                "同步刷新物料目录",
                err => StatusMessage = err);
            return;
        }

        TaskSafeRunner.FireAndForget(
            ReloadCatalogAndMaterialAsync(curId, SelectedMaterial?.SpecCode),
            "同步刷新价格走势数据",
            err => StatusMessage = err);
    }

    public async Task InitializeAsync(long? initialMaterialId)
    {
        await ReloadCatalogAndMaterialAsync(initialMaterialId, fallbackSpecCode: null);
    }

    public async Task SwitchToMaterialAsync(long materialId)
    {
        if (_disposed) return;

        MaterialCatalogItem? found = _allMaterials.FirstOrDefault(m => m.MaterialId == materialId);
        if (found is null)
        {
            await ReloadCatalogAndMaterialAsync(materialId, fallbackSpecCode: null);
            return;
        }

        if (!FilteredMaterials.Any(m => m.MaterialId == materialId))
        {
            MaterialSearchText = string.Empty;
        }

        _suppressMaterialSelectionReload = true;
        try
        {
            SelectedMaterial = found;
        }
        finally
        {
            _suppressMaterialSelectionReload = false;
        }

        await LoadMaterialDatasetAsync(materialId);
    }

    public async Task FollowMaterialAsync(long materialId)
    {
        if (_disposed || IsPinned || CurrentMaterialId == materialId)
        {
            return;
        }

        await SwitchToMaterialAsync(materialId);
    }

    [RelayCommand]
    private void TogglePin()
    {
        IsPinned = !IsPinned;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await ReloadCatalogAndMaterialAsync(CurrentMaterialId, SelectedMaterial?.SpecCode);
    }

    [RelayCommand]
    private void ShowAllSuppliers()
    {
        _hiddenSupplierIds.Clear();
        foreach (SupplierTrendLegendItem item in SupplierLegends)
        {
            item.IsVisible = true;
        }
        NotifyHiddenSuppliersChanged();
    }

    [RelayCommand]
    private void ApplyCustomDateRange()
    {
        if (IsCustomTimeRange)
        {
            RebuildTrendInMemory();
        }
    }

    [RelayCommand]
    private void ConfirmMaterialSearch()
    {
        if (FilteredMaterials.Count == 0)
        {
            return;
        }

        MaterialCatalogItem target = SelectedMaterial is not null
            && FilteredMaterials.Any(m => m.MaterialId == SelectedMaterial.MaterialId)
            ? SelectedMaterial
            : FilteredMaterials[0];

        if (SelectedMaterial?.MaterialId != target.MaterialId)
        {
            SelectedMaterial = target;
            return;
        }

        TaskSafeRunner.FireAndForget(
            LoadMaterialDatasetAsync(target.MaterialId),
            "刷新物料价格走势",
            err => StatusMessage = err);
    }

    public void SelectRuleFromChart(long ruleId)
    {
        SelectedRuleId = ruleId;
        SelectedPurchaseItemId = null;
        PriceTrendRuleGridRow? row = RuleRows.FirstOrDefault(r => r.RuleId == ruleId);
        if (row is not null)
        {
            SelectedRuleRow = row;
            ActiveDetailTabIndex = 0;
        }
    }

    public void SelectSettlementFromChart(long purchaseItemId)
    {
        SelectedPurchaseItemId = purchaseItemId;
        SelectedRuleId = null;
        PriceTrendSettlementGridRow? row = SettlementRows.FirstOrDefault(s => s.PurchaseItemId == purchaseItemId);
        if (row is not null)
        {
            SelectedSettlementRow = row;
            ActiveDetailTabIndex = 1;
        }
    }

    partial void OnMaterialSearchTextChanged(string value)
    {
        RebuildFilteredMaterialCatalog();
    }

    partial void OnSelectedMaterialChanged(MaterialCatalogItem? value)
    {
        if (_suppressMaterialSelectionReload || value is null) return;
        TaskSafeRunner.FireAndForget(
            LoadMaterialDatasetAsync(value.MaterialId),
            "加载物料价格走势",
            err => StatusMessage = err);
    }

    partial void OnSelectedMetricOptionChanged(FilterOption<PriceTrendMetric>? value) => RebuildTrendInMemory();

    partial void OnSelectedTimePresetOptionChanged(FilterOption<string>? value)
    {
        string key = value?.Value ?? "ALL";
        IsCustomTimeRange = string.Equals(key, "CUSTOM", StringComparison.Ordinal);
        if (IsCustomTimeRange && (!CustomFromDate.HasValue || !CustomToDate.HasValue))
        {
            using (SuppressCustomDateAutoApply())
            {
                DateOnly from = TrendModel?.DisplayFrom ?? DateOnly.FromDateTime(DateTime.Today.AddYears(-1));
                DateOnly to = TrendModel?.DisplayTo ?? DateOnly.FromDateTime(DateTime.Today);
                CustomFromDate = from.ToDateTime(TimeOnly.MinValue);
                CustomToDate = to.ToDateTime(TimeOnly.MinValue);
            }
        }

        RebuildTrendInMemory();
    }

    private IDisposable SuppressCustomDateAutoApply()
    {
        _suppressCustomDateAutoApplyDepth++;
        OnPropertyChanged(nameof(IsCustomDateAutoApplySuppressed));
        return new DeferScope(() =>
        {
            _suppressCustomDateAutoApplyDepth = Math.Max(0, _suppressCustomDateAutoApplyDepth - 1);
            OnPropertyChanged(nameof(IsCustomDateAutoApplySuppressed));
        });
    }

    partial void OnIncludeVoidedChanged(bool value) => RebuildTrendInMemory();
    partial void OnIncludeSettlementScatterChanged(bool value) => RebuildTrendInMemory();

    partial void OnSelectedRuleRowChanged(PriceTrendRuleGridRow? value)
    {
        SelectedRuleId = value?.RuleId;
        if (value is not null)
        {
            SelectedPurchaseItemId = null;
        }
    }

    partial void OnSelectedSettlementRowChanged(PriceTrendSettlementGridRow? value)
    {
        SelectedPurchaseItemId = value?.PurchaseItemId;
        if (value is not null)
        {
            SelectedRuleId = null;
        }
    }

    private async Task ReloadCatalogAndMaterialAsync(long? preferredMaterialId, string? fallbackSpecCode)
    {
        if (_disposed) return;

        CancellationToken ct = ResetLoadCts();
        IsBusy = true;
        try
        {
            IReadOnlyList<MaterialCatalogItem> catalog = await _trendService.ListMaterialCatalogAsync(ct);
            ct.ThrowIfCancellationRequested();

            _allMaterials = catalog.ToList();
            RebuildFilteredMaterialCatalog();

            MaterialCatalogItem? target = null;
            if (preferredMaterialId.HasValue)
            {
                target = _allMaterials.FirstOrDefault(m => m.MaterialId == preferredMaterialId.Value);
            }

            if (target is null && !string.IsNullOrWhiteSpace(fallbackSpecCode))
            {
                target = _allMaterials.FirstOrDefault(m => string.Equals(m.SpecCode, fallbackSpecCode, StringComparison.Ordinal));
            }

            target ??= _allMaterials.FirstOrDefault();

            _suppressMaterialSelectionReload = true;
            try
            {
                if (target is not null && !FilteredMaterials.Any(m => m.MaterialId == target.MaterialId))
                {
                    MaterialSearchText = string.Empty;
                }
                SelectedMaterial = target;
            }
            finally
            {
                _suppressMaterialSelectionReload = false;
            }

            if (target is null)
            {
                _currentDataset = null;
                TrendModel = null;
                SupplierLegends.Clear();
                RuleRows.Clear();
                SettlementRows.Clear();
                StatusMessage = "当前账套暂无物料主数据，请先导入物料价格表。";
                return;
            }

            await LoadMaterialDatasetInternalAsync(target.MaterialId, ct);
        }
        catch (OperationCanceledException)
        {
            // 已被更新的切换请求取代，静默取消
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadMaterialDatasetAsync(long materialId)
    {
        if (_disposed) return;

        CancellationToken ct = ResetLoadCts();
        IsBusy = true;
        try
        {
            await LoadMaterialDatasetInternalAsync(materialId, ct);
        }
        catch (OperationCanceledException)
        {
            // 已被更新的切换请求取代，静默取消
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadMaterialDatasetInternalAsync(long materialId, CancellationToken ct)
    {
        MaterialPriceTrendDataset? dataset = await _trendService.LoadDatasetAsync(materialId, ct);
        ct.ThrowIfCancellationRequested();

        _currentDataset = dataset;
        _hiddenSupplierIds.Clear();
        HighlightedSupplierId = null;
        SelectedRuleId = null;
        SelectedPurchaseItemId = null;
        SelectedRuleRow = null;
        SelectedSettlementRow = null;

        if (dataset is null)
        {
            TrendModel = null;
            SupplierLegends.Clear();
            RuleRows.Clear();
            SettlementRows.Clear();
            StatusMessage = "未能找到对应物料记录（可能已被删除或账套已切换）。";
            return;
        }

        // 同步最新统计信息至选中物料对象
        _suppressMaterialSelectionReload = true;
        try
        {
            int idx = _allMaterials.FindIndex(m => m.MaterialId == dataset.Material.MaterialId);
            if (idx >= 0)
            {
                _allMaterials[idx] = dataset.Material;
            }
            SelectedMaterial = dataset.Material;
        }
        finally
        {
            _suppressMaterialSelectionReload = false;
        }

        PopulateDetailTables(dataset);
        RebuildTrendInMemory();
    }

    private void RebuildTrendInMemory()
    {
        if (_currentDataset is null)
        {
            TrendModel = null;
            return;
        }

        PriceTrendMetric metric = SelectedMetricOption?.Value ?? PriceTrendMetric.UnitGrossPrice;
        (DateOnly? winFrom, DateOnly? winTo) = ResolveTimeWindow();

        var options = new MaterialPriceTrendBuildOptions(
            Metric: metric,
            IncludeVoided: IncludeVoided,
            IncludeSettlementScatter: IncludeSettlementScatter,
            WindowFrom: winFrom,
            WindowTo: winTo);

        MaterialPriceTrendModel model = _trendService.BuildTrend(_currentDataset, options);
        TrendModel = model;

        // 重建图例芯片（保留用户已勾选的显隐状态）
        SupplierLegends.Clear();
        foreach (SupplierPriceTrendSeries s in model.Series)
        {
            bool visible = !_hiddenSupplierIds.Contains(s.SupplierId);
            SupplierLegends.Add(new SupplierTrendLegendItem(
                supplierId: s.SupplierId,
                supplierName: s.SupplierName,
                colorIndex: s.ColorIndex,
                activeSegmentCount: s.ActiveSegments.Count,
                settlementPointCount: s.SettlementPoints.Count,
                isVisible: visible,
                onVisibilityChanged: SyncHiddenSuppliersFromLegends));
        }

        NotifyHiddenSuppliersChanged();
        UpdateKpiCards(model);
        UpdateAdvisoryBanner(model);

        StatusMessage =
            $"{_currentDataset.Material.SpecCode} · 窗口 {model.DisplayFrom:yyyy-MM-dd} ~ {model.DisplayTo:yyyy-MM-dd} · 共 {model.Series.Count} 家供应商 / {_currentDataset.Rules.Count} 条规则 / {_currentDataset.Settlements.Count} 笔历史结算";
    }

    private void SyncHiddenSuppliersFromLegends()
    {
        _hiddenSupplierIds.Clear();
        foreach (SupplierTrendLegendItem item in SupplierLegends)
        {
            if (!item.IsVisible)
            {
                _hiddenSupplierIds.Add(item.SupplierId);
            }
        }

        NotifyHiddenSuppliersChanged();
    }

    private void NotifyHiddenSuppliersChanged()
    {
        HiddenSupplierIdsSnapshot = new HashSet<long>(_hiddenSupplierIds);
    }

    private (DateOnly? From, DateOnly? To) ResolveTimeWindow()
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Today);
        string preset = SelectedTimePresetOption?.Value ?? "ALL";
        return preset switch
        {
            "1Y" => (today.AddYears(-1), today),
            "2Y" => (today.AddYears(-2), today),
            "YTD" => (new DateOnly(today.Year, 1, 1), today),
            "CUSTOM" => (
                CustomFromDate.HasValue ? DateOnly.FromDateTime(CustomFromDate.Value) : null,
                CustomToDate.HasValue ? DateOnly.FromDateTime(CustomToDate.Value) : null),
            _ => (null, null)
        };
    }

    private void UpdateKpiCards(MaterialPriceTrendModel model)
    {
        MaterialPriceTrendSummary s = model.Summary;

        if (s.CurrentLowestPrice.HasValue)
        {
            KpiCurrentLowestValue = $"¥ {FinanceMath.FormatMetric(s.CurrentLowestPrice.Value)}";
            KpiCurrentLowestCaption = $"{s.CurrentLowestSupplierName}（{(s.IsCurrentPriceAsOfToday ? "今日生效" : "最新有效规则")}）";
        }
        else
        {
            KpiCurrentLowestValue = "-";
            KpiCurrentLowestCaption = "当前口径无有效报价";
        }

        if (s.HistoricalMinPrice.HasValue && s.HistoricalMaxPrice.HasValue)
        {
            KpiPriceRangeValue =
                $"¥ {FinanceMath.FormatMetric(s.HistoricalMinPrice.Value)} ~ {FinanceMath.FormatMetric(s.HistoricalMaxPrice.Value)}";
            KpiPriceRangeCaption = s.HistoricalMinSupplierName == s.HistoricalMaxSupplierName
                ? $"低/高均来自 {s.HistoricalMinSupplierName}"
                : $"低：{s.HistoricalMinSupplierName} | 高：{s.HistoricalMaxSupplierName}";
        }
        else
        {
            KpiPriceRangeValue = "-";
            KpiPriceRangeCaption = "当前时间窗无有效区间";
        }

        KpiLatestChangeValue = s.LatestChangeSummary;
        KpiLatestChangeCaption = s.GapCount > 0
            ? $"检测到 {s.GapCount} 处价格断档（图中已断开留白）"
            : "同供应商相邻区间衔接连续，无断档";

        KpiCoverageValue = $"{s.ActiveSupplierCount} 家报价 · {s.SettlementPointCount} 笔实算点";
        KpiCoverageCaption =
            $"待批价 {s.PendingRuleCount} 条 · 偏轻实算 {s.UnderweightSettlementCount} 笔 · 超重封顶 {s.OverweightCappedSettlementCount} 笔";
    }

    private void UpdateAdvisoryBanner(MaterialPriceTrendModel model)
    {
        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(model.Summary.MetricAdvisoryNote))
        {
            notes.Add(model.Summary.MetricAdvisoryNote);
        }

        if (!string.IsNullOrWhiteSpace(model.Summary.ScatterHiddenReason))
        {
            notes.Add(model.Summary.ScatterHiddenReason);
        }

        AdvisoryBannerText = string.Join("  |  ", notes);
    }

    private void PopulateDetailTables(MaterialPriceTrendDataset dataset)
    {
        RuleRows.Clear();
        foreach (MaterialPriceRuleView r in dataset.Rules
                     .OrderBy(x => x.IsVoided)
                     .ThenBy(x => x.SupplierName, StringComparer.Ordinal)
                     .ThenByDescending(x => x.EffectiveFrom))
        {
            string baseGrossText = "-";
            string baseNetText = "-";
            if (r.UnitPrice.HasValue)
            {
                decimal gross = r.PricingMode == PricingMode.WeightCappedKg
                    ? FinanceMath.RoundMetric(FinanceMath.RoundMetric(r.DrawingWeight) * FinanceMath.RoundMetric(r.UnitPrice.Value))
                    : FinanceMath.RoundMetric(r.UnitPrice.Value);
                decimal net = r.TaxRate == 0m
                    ? gross
                    : FinanceMath.RoundMetric(gross / (1m + r.TaxRate));
                baseGrossText = FinanceMath.FormatMetric(gross);
                baseNetText = FinanceMath.FormatMetric(net);
            }

            string effToDisplay = MaterialPriceTrendBuilder.IsOpenEndedDate(r.EffectiveTo)
                ? "长期有效"
                : r.EffectiveTo.ToString("yyyy-MM-dd");

            RuleRows.Add(new PriceTrendRuleGridRow(
                RuleId: r.RuleId,
                SupplierId: r.SupplierId,
                SupplierName: r.SupplierName,
                PricingMode: r.PricingMode,
                PricingModeDisplay: r.PricingModeDisplay,
                DrawingWeight: r.DrawingWeight,
                UnitPrice: r.UnitPrice,
                UnitPriceDisplay: r.UnitPrice.HasValue ? FinanceMath.FormatMetric(r.UnitPrice.Value) : "待批价",
                BaselineUnitGrossDisplay: baseGrossText,
                BaselineUnitNetDisplay: baseNetText,
                TaxRate: r.TaxRate,
                EffectiveFrom: r.EffectiveFrom,
                EffectiveTo: r.EffectiveTo,
                EffectiveToDisplay: effToDisplay,
                IsVoided: r.IsVoided,
                PriceRemark: r.PriceRemark));
        }

        SettlementRows.Clear();
        foreach (MaterialSettlementHistoryItem s in dataset.Settlements
                     .OrderByDescending(x => x.DocDate)
                     .ThenByDescending(x => x.PurchaseItemId))
        {
            decimal roundedUnitGross = FinanceMath.RoundMetric(s.ComputedUnitPrice);
            decimal netUnit = s.AppliedTaxRate == 0m
                ? roundedUnitGross
                : FinanceMath.RoundMetric(roundedUnitGross / (1m + s.AppliedTaxRate));

            SettlementDeviationKind devKind = s.AppliedPricingMode == PricingMode.WeightCappedKg && s.IsOverweightCapped
                ? SettlementDeviationKind.OverweightCapped
                : (s.AppliedPricingMode == PricingMode.WeightCappedKg && s.UnitWeightDeviation.HasValue && s.UnitWeightDeviation.Value < 0m
                    ? SettlementDeviationKind.UnderweightDiscount
                    : SettlementDeviationKind.ExactBaseline);

            SettlementRows.Add(new PriceTrendSettlementGridRow(
                PurchaseItemId: s.PurchaseItemId,
                SupplierId: s.SupplierId,
                SupplierName: s.SupplierName,
                DocNo: s.DocNo,
                DocDate: s.DocDate,
                RefDocNo: s.RefDocNo,
                PriceRuleId: s.PriceRuleId,
                PricingModeDisplay: s.PricingModeDisplay,
                Quantity: s.Quantity,
                DeliveryWeight: s.DeliveryWeight,
                AppliedDrawingWeight: s.AppliedDrawingWeight,
                UnitWeightDeviation: s.UnitWeightDeviation,
                AppliedUnitPrice: s.AppliedUnitPrice,
                ComputedUnitPriceExact: FinanceMath.FormatMetric(roundedUnitGross),
                UnitNetPriceDisplay: FinanceMath.FormatMetric(netUnit),
                AppliedTaxRate: s.AppliedTaxRate,
                GrossAmount: s.GrossAmount,
                DeviationKindDisplay: devKind.ToDisplayText(),
                IsLocked: s.IsLocked));
        }

        RulesTabHeader = $"价格区间规则明细 ({RuleRows.Count})";
        SettlementsTabHeader = $"历史实际采购结算明细 ({SettlementRows.Count})";
    }

    private void RebuildFilteredMaterialCatalog()
    {
        string kw = MaterialSearchText.Trim();
        MaterialCatalogItem? prevSelected = SelectedMaterial;

        FilteredMaterials.Clear();
        IEnumerable<MaterialCatalogItem> filtered = string.IsNullOrEmpty(kw)
            ? _allMaterials
            : _allMaterials.Where(m =>
                m.SpecCode.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || m.MaterialName.Contains(kw, StringComparison.OrdinalIgnoreCase));

        foreach (MaterialCatalogItem item in filtered)
        {
            FilteredMaterials.Add(item);
        }

        if (prevSelected is not null && FilteredMaterials.Any(m => m.MaterialId == prevSelected.MaterialId))
        {
            _suppressMaterialSelectionReload = true;
            try
            {
                SelectedMaterial = FilteredMaterials.First(m => m.MaterialId == prevSelected.MaterialId);
            }
            finally
            {
                _suppressMaterialSelectionReload = false;
            }
        }
    }

    private CancellationToken ResetLoadCts()
    {
        CancellationTokenSource? old = _loadCts;
        _loadCts = new CancellationTokenSource();
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
        return _loadCts.Token;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        WeakReferenceMessenger.Default.UnregisterAll(this);
        if (_loadCts is not null)
        {
            try { _loadCts.Cancel(); } catch { }
            _loadCts.Dispose();
            _loadCts = null;
        }
    }
}
