# FinTally 开发与构建规范（AGENTS.md）

本文件定义 FinTally（`.NET 10 + WPF / WPF-UI + SQLite WAL` 本地高精度财务核算与供应商对账桌面应用）的协作约束、版本号管理与构建发布流程。

## 1. 版本号管理与构建发布规范（强制）

**在构建应用时，必须先按本次改动规模更新版本号**，遵循语义化版本格式 `Major.Minor.Patch`（`大版本.中版本.小版本`）：

| 改动级别 | 升级规则 | 典型适用场景 |
| :--- | :--- | :--- |
| **小改动** | 升级**小版本（Patch）** `X.Y.Z → X.Y.(Z+1)` | Bug 修复、文案/术语微调、模板脱敏、列宽/样式/窗体布局细节优化、局部体验修正 |
| **中改动** | 升级**中版本（Minor）** `X.Y.Z → X.(Y+1).0` | 向后兼容的新增功能模块、重要交互流程升级、模板/报表结构扩展或多项功能迭代汇总 |
| **大改动** | 升级**大版本（Major）** `X.Y.Z → (X+1).0.0` | 架构级重构、不向后兼容的数据模型/文件格式契约变更、里程碑式大版本升级 |

### 版本号三处强同步清单

每次升级版本号，**必须同步修改以下 3 处**（三处版本号保持完全一致）：

1. `Directory.Build.props`：`<Version>X.Y.Z</Version>`
2. `installer/FinTally.iss`：`#define MyAppVersion "X.Y.Z"`
3. `src/FinTally.App/ViewModels/MainWindowViewModel.cs`：`_appVersionText = "FinTally vX.Y.Z · 高精度本地财务系统"`

### 标准构建与发布流程

1. 评估相对上一已发布版本的累计改动级别，并同步更新上述 3 处版本号。
2. 运行发布就绪度预检（断言版本号三处一致且安装包配置合规）：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/fintally-release-packaging/scripts/check-release-readiness.ps1 -ExpectedVersion X.Y.Z
   ```
3. 运行静态不变量审计：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/fintally-audit-and-testing/scripts/check-invariants.ps1
   ```
4. 执行一键构建发布脚本（自动执行全量 Release 测试、生成 `publish\win-x64\` 自包含 ReadyToRun 原生程序，并在检测到 Inno Setup 6 时打包离线安装程序）：
   ```powershell
   .\installer\publish.ps1
   ```
5. 核验 `publish\win-x64\FinTally.App.exe` 文件版本与目标版本一致，且目录中不包含 `.pdb` 文件；保持 `publish\` 在 `.gitignore` 中，勿将产物提交至 Git。

## 2. 核心架构与业务红线

- **严格单向分层**：`FinTally.Domain`（零外部包依赖）← `FinTally.Application` ← `FinTally.Infrastructure` / `FinTally.App`。UI 层严禁直接引用 SQLite、Dapper、ClosedXML 或 MiniExcel。
- **财务零浮点精度**：Domain 与 Application 层严禁使用 `double` / `float` 参与金融算术，统一使用 `decimal` 与 `MidpointRounding.AwayFromZero`；数据库采用定点放大整型（金额 `×10^4`、重量/单价/数量/税率 `×10^6`）。
- **导出模板与数据安全**：
  - 导出的示例模板文件严禁包含真实客户/供应商名称，统一使用脱敏示例数据；
  - 导出模板与标准采购开单需按各列典型存储长度及实际内容自适应设置列宽；
  - 严禁修改 `installer/FinTally.iss` 中的 `AppId`，严禁在卸载或升级时删除用户账套数据目录。
- **桌面端交互稳定性**：
  - 严禁在 `FinTally.App` 中使用裸 fire-and-forget（`_ = ...Async()`），统一使用 `TaskSafeRunner.FireAndForget`；
  - 主窗体及弹出窗口保持合理最小尺寸约束；最小化主窗口时始终保留任务栏图标。

## 3. 项目专项技能索引

涉及以下专项领域时，请先阅读 `.agents/skills/` 下对应的 `SKILL.md`：

- 财务领域与对账算法：`.agents/skills/fintally-financial-domain/SKILL.md`
- Excel 编解码与模板契约：`.agents/skills/fintally-excel-codecs/SKILL.md`
- SQLite 持久化与备份迁移：`.agents/skills/fintally-sqlite-persistence/SKILL.md`
- WPF-UI 桌面端与 MVVM：`.agents/skills/fintally-wpf-mvvm-ui/SKILL.md`
- 审计与自动化测试：`.agents/skills/fintally-audit-and-testing/SKILL.md`
- 版本升级与离线打包：`.agents/skills/fintally-release-packaging/SKILL.md`
