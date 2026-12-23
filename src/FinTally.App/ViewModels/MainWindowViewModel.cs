using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using FinTally.App.Helpers;
using FinTally.App.Services;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Application.Services;
using FinTally.Domain.ValueObjects;
using Microsoft.Win32;

namespace FinTally.App.ViewModels;

public sealed record NavItem(string Key, string Title, string Subtitle, object ViewModel);

public sealed partial class MainWindowViewModel
    : ObservableObject,
      IRecipient<NavigateToAccountingBatchMessage>,
      IRecipient<NavigateToModuleMessage>,
      IRecipient<QueryAnyOperationBusyMessage>
{
    private readonly DashboardViewModel _dashboardVm;
    private readonly PurchaseManagementViewModel _purchaseVm;
    private readonly MaterialManagementViewModel _materialVm;
#if !FINTALLY_TEST_LITE
    private readonly AccountingCenterViewModel _accountingVm;
    private readonly ReconciliationWorkbenchViewModel _reconcileVm;
    private readonly SettingsBackupViewModel _settingsVm;
    private readonly SystemManagementViewModel _systemVm;
#endif

    public ObservableCollection<NavItem> NavigationItems { get; } = [];

    [ObservableProperty] private NavItem? _selectedNavItem;
    [ObservableProperty] private object? _currentViewModel;
    [ObservableProperty] private string _appVersionText = "FinTally v1.7.0 · 高精度本地财务系统";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasGlobalError))] private string _globalErrorBanner = string.Empty;

    public bool HasGlobalError => !string.IsNullOrWhiteSpace(GlobalErrorBanner);

    public bool IsAnyOperationBusy =>
        _dashboardVm.IsBusy
        || _purchaseVm.IsBusy
        || _materialVm.IsBusy
#if !FINTALLY_TEST_LITE
        || _accountingVm.IsBusy
        || _reconcileVm.IsBusy
        || _settingsVm.IsBusy
        || _systemVm.IsBusy
#endif
        ;

    public void NavigateToModule(string moduleKey)
    {
        if (!AppEditionPolicy.IsModuleEnabled(moduleKey))
        {
            return;
        }

        NavItem? target = NavigationItems.FirstOrDefault(
            n => string.Equals(n.Key, moduleKey, StringComparison.OrdinalIgnoreCase));
        if (target is not null)
        {
            SelectedNavItem = target;
        }
    }

    [RelayCommand]
    private void DismissGlobalError() => GlobalErrorBanner = string.Empty;

    public MainWindowViewModel(
        DashboardViewModel dashboardVm,
        PurchaseManagementViewModel purchaseVm,
        MaterialManagementViewModel materialVm
#if !FINTALLY_TEST_LITE
        , AccountingCenterViewModel accountingVm
        , ReconciliationWorkbenchViewModel reconcileVm
        , SettingsBackupViewModel settingsVm
        , SystemManagementViewModel systemVm
#endif
    )
    {
        _dashboardVm = dashboardVm;
        _purchaseVm = purchaseVm;
        _materialVm = materialVm;
#if !FINTALLY_TEST_LITE
        _accountingVm = accountingVm;
        _reconcileVm = reconcileVm;
        _settingsVm = settingsVm;
        _systemVm = systemVm;
#endif

        NavigationItems.Add(new NavItem(
            "dashboard",
            "概览看板",
            AppEditionPolicy.ShowDashboardQuickBackup ? "账套统计与备份状态" : "账套运行与统计概览",
            _dashboardVm));
        NavigationItems.Add(new NavItem("purchase", "采购开单", "导入防重与标准开单导出", _purchaseVm));
        NavigationItems.Add(new NavItem("material", "物料与价格", "区间定价与供应商别名", _materialVm));
#if !FINTALLY_TEST_LITE
        NavigationItems.Add(new NavItem("accounting", "财务核算", "公斤封顶与2位价税反算", _accountingVm));
        NavigationItems.Add(new NavItem("reconcile", "供应商对账", "标准开单双视图核销", _reconcileVm));
        NavigationItems.Add(new NavItem("settings", "设置与备份", "参数配置、热备份与日志", _settingsVm));
        NavigationItems.Add(new NavItem("system", "系统管理", "数据维护与高危管理", _systemVm));
#endif

        SelectedNavItem = NavigationItems[0];
        CurrentViewModel = NavigationItems[0].ViewModel;

        WeakReferenceMessenger.Default.Register<NavigateToAccountingBatchMessage>(this);
        WeakReferenceMessenger.Default.Register<NavigateToModuleMessage>(this);
        WeakReferenceMessenger.Default.Register<QueryAnyOperationBusyMessage>(this);
    }

    public void Receive(QueryAnyOperationBusyMessage message)
    {
        message.Reply(IsAnyOperationBusy);
    }

    public void Receive(NavigateToModuleMessage message)
    {
        NavigateToModule(message.ModuleKey);
    }

    private bool _suppressNextAccountingAutoLoad;

    public void Receive(NavigateToAccountingBatchMessage message)
    {
#if !FINTALLY_TEST_LITE
        if (!AppEditionPolicy.IsModuleEnabled("accounting"))
        {
            return;
        }

        NavItem? accNav = NavigationItems.FirstOrDefault(n => n.Key == "accounting");
        if (accNav is not null)
        {
            _suppressNextAccountingAutoLoad = true;
            try
            {
                SelectedNavItem = accNav;
            }
            finally
            {
                _suppressNextAccountingAutoLoad = false;
            }

            TaskSafeRunner.FireAndForget(
                _accountingVm.LoadAndSelectBatchAsync(message.BatchId),
                "跳转财务核算中心",
                err => GlobalErrorBanner = err);
        }
#endif
    }

    partial void OnSelectedNavItemChanged(NavItem? value)
    {
        if (value is null || !AppEditionPolicy.IsModuleEnabled(value.Key)) return;
        GlobalErrorBanner = string.Empty;
        CurrentViewModel = value.ViewModel;

        // P1-10：全部通过 TaskSafeRunner 安全捕获异常并写入日志，彻底消除裸 fire-and-forget 吞异常
        if (ReferenceEquals(value.ViewModel, _dashboardVm))
        {
            TaskSafeRunner.FireAndForget(_dashboardVm.RefreshAsync(), "加载概览看板", err => GlobalErrorBanner = err);
        }
        else if (ReferenceEquals(value.ViewModel, _purchaseVm))
        {
            TaskSafeRunner.FireAndForget(_purchaseVm.LoadAllAsync(), "加载采购开单", err => GlobalErrorBanner = err);
        }
        else if (ReferenceEquals(value.ViewModel, _materialVm))
        {
            TaskSafeRunner.FireAndForget(_materialVm.LoadAllAsync(), "加载物料价格库", err => GlobalErrorBanner = err);
        }
#if !FINTALLY_TEST_LITE
        else if (ReferenceEquals(value.ViewModel, _accountingVm))
        {
            if (!_suppressNextAccountingAutoLoad)
            {
                TaskSafeRunner.FireAndForget(_accountingVm.LoadAllAsync(), "加载财务核算中心", err => GlobalErrorBanner = err);
            }
        }
        else if (ReferenceEquals(value.ViewModel, _reconcileVm))
        {
            TaskSafeRunner.FireAndForget(_reconcileVm.LoadAllAsync(), "加载对账工作台", err => GlobalErrorBanner = err);
        }
        else if (ReferenceEquals(value.ViewModel, _settingsVm))
        {
            TaskSafeRunner.FireAndForget(_settingsVm.RefreshAsync(), "加载系统设置与备份", err => GlobalErrorBanner = err);
        }
        else if (ReferenceEquals(value.ViewModel, _systemVm))
        {
            TaskSafeRunner.FireAndForget(_systemVm.RefreshAsync(), "加载系统管理", err => GlobalErrorBanner = err);
        }
#endif
    }

    public async Task InitializeAsync()
    {
        await _dashboardVm.RefreshAsync();
    }
}
