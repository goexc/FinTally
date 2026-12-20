# FinTally WPF-UI 视觉规范与 MVVM 模板

## 1. WPF-UI Fluent 视觉令牌（Light + Mica）

FinTally 定位为冷静、高密度、高可读性的本地专业财务工作台，沿用以下统一配色与布局约定：

| 用途 | 色彩 / 样式约定 |
| :--- | :--- |
| 窗口壳层 | `<ui:FluentWindow ExtendsContentIntoTitleBar="True" WindowBackdropType="Mica">` + `<ui:TitleBar>` |
| 主题字典 | `<ui:ThemesDictionary Theme="Light" />` + `<ui:ControlsDictionary />` |
| 左侧导航栏背景 / 边框 | `#F7F8FA` / `#E5E7EB`；悬停 `#ECEEF2`；选中 `#E0E7FF` |
| 主工作区背景 | `#FFFFFF`，外边距 `Padding="28,22"` |
| 页面标题 / 状态副文 | `#111827` (`22pt SemiBold`) / `#4B5563` (`12.5pt`) |
| 筛选卡片容器 | `Background="#F9FAFB" BorderBrush="#E5E7EB" BorderThickness="1" CornerRadius="8"` |
| 快捷维护 / 警示提示条 | `Background="#FFFBEB" BorderBrush="#FDE68A" Foreground="#92400E"/"#78350F"` |
| 全局错误横幅 | `Background="#FEF2F2" BorderBrush="#FCA5A5" Foreground="#B91C1C"` |
| 版本徽章 | `Background="#EEF2FF" Foreground="#3730A3" CornerRadius="8"` |
| 按钮语义（`ui:Button`） | 主动作 `Appearance="Primary"`；警告/裁决 `Appearance="Caution"`；取消/危险 `Appearance="Danger"` |

## 2. 六大内置模块与消息拓扑

| 导航 Key | 标题 | ViewModel | 监听消息 |
| :--- | :--- | :--- | :--- |
| `dashboard` | 概览看板 | `DashboardViewModel` | `DatabaseRestoredMessage` |
| `purchase` | 采购开单 | `PurchaseManagementViewModel` | `DatabaseRestoredMessage`（发送 `NavigateToAccountingBatchMessage`） |
| `material` | 物料与价格 | `MaterialManagementViewModel` | `DatabaseRestoredMessage` |
| `accounting` | 财务核算 | `AccountingCenterViewModel` | `DatabaseRestoredMessage` |
| `reconcile` | 供应商对账 | `ReconciliationWorkbenchViewModel` | `DatabaseRestoredMessage` |
| `settings` | 设置与备份 | `SettingsBackupViewModel` | 发送 `DatabaseRestoredMessage` 并立即自刷新 |
| Shell | 主窗口 | `MainWindowViewModel` | `NavigateToAccountingBatchMessage` |

## 3. 标准页面 ViewModel 骨架

```csharp
public sealed partial class SampleModuleViewModel
    : ObservableObject, IRecipient<DatabaseRestoredMessage>
{
    private CancellationTokenSource? _opCts;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusMessage = "就绪";

    public bool IsNotBusy => !IsBusy;

    public SampleModuleViewModel(/* Application Services */)
    {
        WeakReferenceMessenger.Default.Register(this);
    }

    public void Receive(DatabaseRestoredMessage message)
    {
        // 清空本地选中态/分页缓存后重载
        TaskSafeRunner.FireAndForget(LoadAllAsync(), "恢复后重载模块数据", err => StatusMessage = err);
    }

    [RelayCommand]
    private void CancelOperation()
    {
        if (_opCts is not null && !_opCts.IsCancellationRequested)
        {
            _opCts.Cancel();
            StatusMessage = "正在取消当前后台任务，请稍候...";
        }
    }

    [RelayCommand]
    public async Task LoadAllAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        using var cts = new CancellationTokenSource();
        _opCts = cts;
        try
        {
            // 调用 Application Service(..., cts.Token)
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "操作已取消。";
        }
        finally
        {
            if (ReferenceEquals(_opCts, cts)) _opCts = null;
            IsBusy = false;
        }
    }
}
```
