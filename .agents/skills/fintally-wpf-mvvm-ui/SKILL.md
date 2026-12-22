---
name: fintally-wpf-mvvm-ui
description: >-
  Use this skill when creating or modifying WPF Views, Dialogs, ViewModels,
  navigation, messaging, DataGrid virtualization, or WPF-UI Fluent styling in
  FinTally.App (App.xaml, MainWindow.xaml, Views/*, ViewModels/*, Helpers/*).
---

# FinTally WPF-UI Fluent 桌面端与 MVVM 开发规范

用于指导 `FinTally.App`（`.NET 10 Windows` + `WPF-UI 4.3.0` + `CommunityToolkit.Mvvm 8.4.2`）的视图、弹窗、ViewModel 及桌面交互开发。色彩规范、导航注册与代码模板见 [ui-conventions.md](./references/ui-conventions.md)。

## 1. 分层与 DI 注册规范

- **严格单向依赖**：View / ViewModel 仅调用 `FinTally.Application` 的 Services 与 Abstractions，以及 `FinTally.Domain` 的纯值对象（如 `FinanceMath`、`TextNormalizer`）；**禁止在 `FinTally.App` 中直接编写 SQL、打开 `SqliteConnection` 或操作 `ClosedXML`/`MiniExcel`**。
- **新增一级模块页面时的 4 处必配**：
  1. `App.xaml.cs`：`services.AddSingleton<XxxViewModel>()`；
  2. `App.xaml`：在 `Application.Resources` 注册 `<DataTemplate DataType="{x:Type vm:XxxViewModel}"><views:XxxView /></DataTemplate>`；
  3. `MainWindowViewModel`：注入 VM，在 `NavigationItems` 注册 `NavItem`，并在 `OnSelectedNavItemChanged` 通过 `TaskSafeRunner.FireAndForget` 触发数据加载；
  4. 新 VM 实现 `IRecipient<DatabaseRestoredMessage>`。

## 2. 桌面稳定性与并发铁律

1. **严禁裸 Fire-and-Forget（P1-10）**：
   - 禁止使用 `_ = LoadAllAsync();` 或无异常捕获的 `async void`；导航切换与消息回调一律使用 `TaskSafeRunner.FireAndForget(task, "中文操作名", err => ...)`，确保异常写入 Serilog 并展示于 `GlobalErrorBanner` 或页面 `StatusMessage`。
2. **数据库恢复后全员重置缓存（P1-4）**：
   - 所有持有账套状态的单例 ViewModel **必须**实现 `IRecipient<DatabaseRestoredMessage>` 并在构造函数中 `WeakReferenceMessenger.Default.Register(this)`；收到恢复消息后立即清空选中项、复位页码并异步重载，绝不残留恢复前旧库数据。
3. **长耗时任务防重入与可取消**：
   - 使用 `[ObservableProperty] [NotifyPropertyChangedFor(nameof(IsNotBusy))] private bool _isBusy;`；
   - 视图顶部放置折叠式 `ProgressBar`（`IsBusy == true` 时显示），操作区与筛选区绑定 `IsEnabled="{Binding IsNotBusy}"`，耗时批处理/导入/导出配套 `_opCts`（`CancellationTokenSource`）与 `Appearance="Danger"` 的「取消任务」按钮。
4. **单实例互斥锁保护（P1-11）**：
   - `App.xaml.cs` 中的单实例锁按 `Local\FinTally_SingleInstance_{dbHash}` 隔离（兼容多用户/RDP）并借助 `FindWindow(null, MainWindowTitle)` 唤醒置顶已有窗口；**修改 `MainWindow.Title` 时务必同步更新 `App.MainWindowTitle` 常量**！

## 3. 财务交互与大数据渲染规范

- **分页与虚拟化**：明细表统一后端分页（`PageSize = 500`），`DataGrid` 保持只读虚拟化，禁止一次性将数万行直接装入 `ObservableCollection` 阻塞 UI 线程。
- **数值输入与展示**：
  - 用户输入的金额/重量/容差解析必须使用 `decimal.TryParse(..., NumberStyles.Number, CultureInfo.InvariantCulture, out ...)`；
  - 金额汇总与展示统一 `FinanceMath.FormatAmount2`（固定 2 位小数 `F2`），单重/单价/数量等业务度量展示用 `FinanceMath.FormatMetric`（最多 2 位小数 `0.##`），税率百分比展示用 `FinanceMath.FormatExact`。
- **破坏性操作与锁定态前置防护**：
  - 删除、撤销批次、确认核销、反核销、恢复备份前必须弹出中文 `MessageBox` 二次确认；
  - 对 `IsLocked == true` 记录的修改/补重/裁决在 ViewModel 层前置提示「已核销锁定」并直接拦截，同时后端 Service/Repository 保留硬校验；
  - 导入预览弹窗的 `CanCommit` 必须同时满足：非文件重复、无 `Invalid` 阻断行、且至少存在 1 条新增或勾选覆盖的冲突行（P2-6）。
- **弹窗复用规范**：新增预览或裁决弹窗（如 `PurchaseImportPreviewWindow`、`ManualPriceRuleDialog`）保持 `Owner = Application.Current.MainWindow` 与 `WindowStartupLocation="CenterOwner"`，操作完成通过 `DialogResult` 返回并刷新主列表。

## 4. 验证步骤

1. 编译桌面端并检查 XAML/源生成器零错误：
   `dotnet build src/FinTally.App/FinTally.App.csproj --configuration Release`
2. 人工检查清单：
   - 新增 ViewModel 是否注册 `DatabaseRestoredMessage`？
   - 是否存在裸 `_ = ` 调用？
   - 跨模块跳转是否通过 `WeakReferenceMessenger`（如 `NavigateToAccountingBatchMessage`）？
   - 如更改主窗口标题或版本号，是否同步更新 `App.MainWindowTitle` 与 `MainWindowViewModel.AppVersionText`？
