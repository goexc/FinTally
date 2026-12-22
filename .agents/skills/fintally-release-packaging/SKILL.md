---
name: fintally-release-packaging
description: >-
  Use this skill when bumping the FinTally application version, building the
  self-contained win-x64 ReadyToRun release, packaging the Inno Setup 6 offline
  installer (installer/publish.ps1, installer/FinTally.iss), or verifying
  Windows release readiness and upgrade data safety.
---

# FinTally 版本升级与 Windows 离线发布打包流程

用于执行 FinTally 的版本号同步、全量 Release 测试、自包含 ReadyToRun 原生发布以及 Inno Setup 6 离线安装程序构建。

## 1. 版本号升级规则与三处强同步清单

构建应用前必须先按改动规模更新语义化版本号（`Major.Minor.Patch`）：
- **小改动** → 升级小版本（Patch，`X.Y.Z -> X.Y.(Z+1)`）：Bug 修复、文案/样式/列宽微调、脱敏或小幅体验优化；
- **中改动** → 升级中版本（Minor，`X.Y.Z -> X.(Y+1).0`）：向后兼容的新增模块、核心交互改造或多项中等迭代汇总；
- **大改动** → 升级大版本（Major，`X.Y.Z -> (X+1).0.0`）：架构级重构或不向后兼容的重大变更。

每次变更版本（例如 `1.2.0 -> 1.3.0`）必须同时修改以下 3 处，否则安装程序名、程序集元数据与侧边栏徽章将失配：

1. `Directory.Build.props`：`<Version>X.Y.Z</Version>`
2. `installer/FinTally.iss`：`#define MyAppVersion "X.Y.Z"`
3. `src/FinTally.App/ViewModels/ShellViewModels.cs`：`_appVersionText = "FinTally vX.Y.Z · 高精度本地财务系统"`

## 2. 安装包与离线升级红线（`installer/FinTally.iss`）

- **严禁修改 `AppId`**（`{{D9C83B4A-7F1B-4C72-9B2D-F1A7A88E1001}`）：变更 `AppId` 会导致老用户覆盖升级时产生双安装条目。
- **永久保留本地账套数据**：所有账套数据库、热备份与日志位于 `%LocalAppData%\FinTally\`；严禁在 `[UninstallDelete]` 或脚本中添加清理 `%LocalAppData%\FinTally` 的指令。
- **低权限离线可用**：保持 `PrivilegesRequired=lowest`（普通财务电脑无需管理员权限即可安装）及基于内置 `compiler:Default.isl` 的内联中文 `[Messages]`（无需外部额外下载 `ChineseSimplified.isl`）。
- **保持 `PublishSingleFile=false` + `PublishReadyToRun=true`**：确保 SQLite 原生库 (`e_sqlite3.dll`)、WPF 资源与冷启动性能稳定。

## 3. 标准发布执行步骤

1. **运行发布前就绪预检**（[check-release-readiness.ps1](./scripts/check-release-readiness.ps1)）：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/fintally-release-packaging/scripts/check-release-readiness.ps1
   # 若已指定目标版本号，可额外断言：
   powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/fintally-release-packaging/scripts/check-release-readiness.ps1 -ExpectedVersion 1.2.0
   ```
2. **运行静态不变量检查**（建议配合 `fintally-audit-and-testing`）：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/fintally-audit-and-testing/scripts/check-invariants.ps1
   ```
3. **执行一键发布与离线打包脚本**：
   ```powershell
   # 完整流程：清理旧目录 -> 全量 Release 单元/集成测试 -> win-x64 自包含 R2R 发布 -> Inno Setup 打包
   .\installer\publish.ps1
   ```
   - 常用参数：
     - `.\installer\publish.ps1 -SkipInstaller`：仅生成绿色自包含目录 `publish\win-x64\`；
     - `.\installer\publish.ps1 -SkipTests`：仅在刚刚跑完完整测试且无代码修改时跳过重复测试（正式发版禁止跳过测试）。

## 4. 产物验收清单

发布完成后，核验以下输出：
1. `publish\win-x64\FinTally.App.exe` 存在，且目录中**不含** `.pdb` 调试符号文件（`DebugSymbols=false`）；
2. 若本机安装有 Inno Setup 6，检查 `publish\installer\FinTally_Setup_v<Version>_win-x64.exe` 已生成且体积合理；
3. 验证升级/卸载不会触动 `%LocalAppData%\FinTally\data\fintally.db` 与 `backups\`；
4. 确认 `publish\` 目录保持在 `.gitignore` 中，勿将发布产物误提交至 Git 仓库。
