---
name: fintally-audit-and-testing
description: >-
  Use this skill when writing xUnit unit or integration tests, reviewing code for
  financial precision or architectural regressions, running the 100k-row SQLite
  benchmark, or auditing changes across FinTally.Domain.Tests and
  FinTally.Integration.Tests.
---

# FinTally 全链路财务审计、回归测试与压测规范

用于指导 FinTally 的代码审查、财务精度与架构不变量扫描、xUnit 测试编写以及 10 万行 SQLite 性能回归验证。

## 1. 测试套件分布与落点规范

| 测试项目 | 测试文件 | 覆盖范围 |
| :--- | :--- | :--- |
| `FinTally.Domain.Tests` | `PricingCalculatorTests.cs` | 公斤封顶/偏轻/等重/按件固定、2 位四舍五入 (`AwayFromZero`) 与价税守恒 |
| `FinTally.Domain.Tests` | `MatchingDedupReconcileTests.cs` | 引用单号月份提取、区间重叠扫描线、4 桶去重、对账精确键与降级匹配、税率容差独立校验 |
| `FinTally.Integration.Tests` | `SqliteDatabaseIntegrationTests.cs` | 迁移幂等、供应商别名、批次撤销、热备份恢复、**10 万行 SQLite 吞吐与汇总基准** |
| `FinTally.Integration.Tests` | `Phase2ExcelAndWorkflowIntegrationTests.cs` | 附件 1/2/3 解析导出、三层防重、格式 A 回读闭环 |
| `FinTally.Integration.Tests` | `Phase3AccountingIntegrationTests.cs` | 批量核算、缺重补录重算、月内多价人工裁决、平铺/格式 A 导出 |
| `FinTally.Integration.Tests` | `Phase4ReconciliationIntegrationTests.cs` | 供应商自动识别、双视图对账、核销锁定回写发票号、4-Sheet 差异报告 |
| `FinTally.Integration.Tests` | `AuditRemediationIntegrationTests.cs` | 架构审计专项回归（`P1-1 ~ P2-9`：智能补价、拆仓消歧、FTS5、512KB MiniExcel 流式等） |

### 编写集成测试的 4 条硬规范

1. **独立临时账套目录**：在构造函数中以 `Path.Combine(Path.GetTempPath(), "FinTally*_" + Guid.NewGuid().ToString("N"))` 创建隔离目录，`DatabaseOptions` 指向该目录下的独立 `.db` 与 `backups/`，绝不污染 `%LocalAppData%\FinTally\`。
2. **Windows SQLite 文件锁清理**：所有集成测试类必须实现 `IDisposable`，在 `Dispose()` 中**先调用 `SqliteConnection.ClearAllPools()`**，再 `try { Directory.Delete(_tempDir, recursive: true); } catch { }`。
3. **测试用 Excel 动态生成**：使用 `ClosedXML` 在 `_tempDir` 内即时生成 `.xlsx` 测试夹具（如需验证 MiniExcel 大文件通道，直接调用 `MaterialMasterParser.ParseStreamingMiniExcel` — 已对 `FinTally.Integration.Tests` 开放 `InternalsVisibleTo`）。
4. **断言财务守恒律**：每条涉及核算的测试必须同时断言 `Assert.Equal(result.GrossAmount, result.NetAmount + result.TaxAmount)` 及精确 2 位小数。

## 2. 自动化静态不变量审计

在提交改动或执行 Code Review 时，先运行内置静态审计脚本：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/fintally-audit-and-testing/scripts/check-invariants.ps1
```

脚本位置：[check-invariants.ps1](./scripts/check-invariants.ps1)，自动检查以下 7 类高危回退：
1. **浮点泄漏**：`FinTally.Domain` / `FinTally.Application` 除 `FinanceMath.NormalizeExcelDouble` 外是否出现 `double`/`float`；
2. **银行家舍入风险**：`src/` 下是否存在未显式指定 `MidpointRounding.AwayFromZero` 的 `Math.Round(` 调用；
3. **裸 Fire-and-Forget**：`FinTally.App` 是否出现 `_ = ...Async(` 吞异常写法；
4. **分层越权**：`FinTally.Domain.csproj` 是否意外引入外部包或项目引用；`FinTally.App` 是否直接引用 `Microsoft.Data.Sqlite`、`Dapper`、`ClosedXML` 或 `MiniExcelLibs`；
5. **WAL 锁探测误放**：`PRAGMA journal_mode` 是否违规出现在 `SqliteConnectionFactory.cs`；
6. **单实例唤醒失配**：`MainWindow.xaml` 窗口标题与 `App.xaml.cs` 中 `MainWindowTitle` 是否一致；
7. **集成测试连接池泄漏**：`tests/FinTally.Integration.Tests` 中实现 `IDisposable` 的测试类是否均调用了 `SqliteConnection.ClearAllPools()`。

## 3. 人工深度审计清单（脚本之外必查项）

- **锁定保护闭环**：新写操作（修改、覆盖、重算、撤销、删除）是否均拦截 `is_locked = 1`？
- **双通道一致性**：改动 `MaterialMasterParser` 或 `AccountingFlatExcelExporter` 时，ClosedXML 与 MiniExcel 两条路径是否完全同步？
- **数据库恢复缓存一致**：新增单例 ViewModel 是否订阅 `DatabaseRestoredMessage`？
- **增量迁移安全**：是否动了历史迁移（v1–v5）？新增可覆盖列是否同步更新 `purchase_item_revisions` 与 `RevertBatchItemsAsync`？

## 4. 全量回归与定向测试命令

```powershell
# 1. 运行静态不变量审计
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/fintally-audit-and-testing/scripts/check-invariants.ps1

# 2. 运行全量单元 + 集成 + 10 万行性能回归测试（Release）
dotnet test FinTally.sln --configuration Release --verbosity normal

# 3. 定向运行单个测试类或用例
dotnet test tests/FinTally.Integration.Tests/FinTally.Integration.Tests.csproj --configuration Release --filter "FullyQualifiedName~AuditRemediationIntegrationTests"
```
