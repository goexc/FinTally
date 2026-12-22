---
name: fintally-sqlite-persistence
description: >-
  Use this skill when modifying SQLite schema migrations, Dapper/ADO.NET repositories,
  fixed-point integer columns, FTS5 trigram search, ambient UnitOfWork transactions,
  revision-safe batch reverts, or VACUUM INTO backup/restore logic in
  FinTally.Infrastructure/Persistence.
---

# FinTally SQLite 持久化、迁移与备份开发规范

用于指导 `FinTally.Infrastructure/Persistence/` 下的数据库演进、仓储编写、高性能批量读写与本地热备份恢复。完整表清单、枚举映射与迁移模板见 [schema-and-patterns.md](./references/schema-and-patterns.md)。

## 1. 定点存储与枚举映射铁律

- **绝不存 `REAL`/浮点列**：金额使用 `INTEGER` 列并后缀 `_scaled4`（通过 `FinanceMath.ToScaled4` / `FromScaled4` 转换，写入时按 2 位小数舍入，列名保持向下兼容）；业务度量（重量、单价、数量）后缀 `_scaled6`（`ToScaled6` / `FromScaled6`，写入时按 2 位小数舍入）；**税率比例列**（`tax_rate_scaled6` / `applied_tax_rate_scaled6`）**必须专用** `FinanceMath.ToScaled6TaxRate`（保留 6 位小数比例，防止 `1.5%` = `0.015` 被误舍入为 `0.02`）。这样 SQL `SUM()` 天然零浮点漂移。
- **日期与时间统一 ISO 文本**：`DateOnly` 通过 `SqliteEnumMapper.ToDbDate` / `FromDbDate` 存取（`yyyy-MM-dd`）；时间戳使用 `SqliteEnumMapper.NowIso()`（`yyyy-MM-dd HH:mm:ss`）。
- **枚举双向严格映射**：数据库全部存储全大写下划线文本（如 `WEIGHT_CAPPED_KG`、`MATCHED_TOLERANCE`），并配合 SQL `CHECK` 约束；新增或变更枚举值时，**必须同步修改** `DomainEnums.cs`、`SqliteEnumMapper.cs` 与新迁移中的表约束。

## 2. 幂等 Schema 迁移规范（`SqliteDatabaseInitializer`）

- 当前基线：`CurrentSchemaVersion = 5`（基于 `PRAGMA user_version`；v5 将旧库全部存量数据中超过 2 位小数的金额与度量字段一律按四舍五入 `AwayFromZero` 归整至 2 位，涵盖采购明细、冲突快照、物料价格规则、核算快照、历史对账明细/会话汇总及系统容差，含已核销锁定记录；税率保持 6 位比例精度）。
- **严禁修改历史迁移 SQL（v1–v5）**：任何结构变更必须：
  1. 递增 `CurrentSchemaVersion`（如 `5 -> 6`）；
  2. 新增 `MigrationV6Sql` 与 `if (currentVersion < 6)` 块，在单事务内执行 DDL 并更新 `PRAGMA user_version = 6;`；
  3. 确保全新空库从 `0 -> N` 顺序执行与旧版本库从 `N-1 -> N` 升级结果完全一致；
  4. 重复调用 `InitializeAsync()` 必须完全幂等。
- **`PRAGMA journal_mode = WAL;` 只在 `InitializeAsync` 及恢复主库后写入一次**，不要在 `SqliteConnectionFactory.OpenConnectionAsync` 里重复执行（防止每次借出连接触发写探测锁）。连接级轻量 PRAGMA 固定保持：`foreign_keys = ON`、`busy_timeout = 5000`、`synchronous = FULL`、`cache_size = -65536`、`temp_store = MEMORY`、`mmap_size = 268435456`。

## 3. 事务、批处理与高性能查询规范

- **环境事务协作（`IUnitOfWork` / `AsyncLocal`）**：
  - 跨仓储原子写操作在 Application Service 层包裹 `_unitOfWork.ExecuteInTransactionAsync(...)`（天然支持嵌套复用外层事务）。
  - 仓储写方法统一使用 `await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);`，复用 `session.Transaction`；仅当 `session.Transaction is null` 时自建并提交事务。
- **SQLite 参数上限分片**：涉及 `IN @Keys` 的查询（如 `GetExistingSnapshotsByKeysAsync`）必须按 `Chunk(500)` 分批，避免触及 SQLite 参数变量上限。
- **高频批量写入复用预编译命令**：如 `BulkInsertVouchersAndItemsAsync`、`SaveCalculationsBatchAsync`，在单事务内复用意图明确的 `SqliteCommand` + 强类型 `SqliteParameter` 赋值循环，避免逐行 Dapper 反射与重复 SQL 解析，满足 10 万行秒级入库/核算要求。
- **FTS5 Trigram 全文索引维护**：
  - 表 `purchase_items_fts`（`tokenize='trigram'`）索引 `ref_doc_no, material_name, spec`，仅对 `>= 3` 字符关键词走 FTS5 + `purchase_vouchers` `UNION` 检索，短于 3 字符走常规 `LIKE`。
  - 大批量插入（`>= 5,000` 行）时先 `DROP TRIGGER trg_purchase_items_fts_ai`，写完后单次 `INSERT INTO purchase_items_fts ...` 批量回填并重建触发器，消除逐行 FTS 写放大；**若 `purchase_items` 新增或改名被索引列，务必同步更新触发器及批量重建 SQL**。
- **冲突覆盖快照与安全撤销**：
  - `ApplyConflictOverwritesAsync` 覆盖已有明细前，必须先将旧值快照写入 `purchase_item_revisions`（含 `prev_pricing_mode`、`prev_last_updated_batch_id` 等）。若 `purchase_items` 增加可被冲突覆盖的可变列，必须同步扩展 `purchase_item_revisions` 及 `RevertBatchItemsAsync` 的还原逻辑！
  - `CanRevertBatchAsync` / `RevertBatchItemsAsync` 必须严检 `is_locked = 1`，已核销锁定批次严禁撤销。

## 4. 在线热备份与安全恢复（`SqliteBackupService`）

- 重要破坏性写操作（导入提交、批次撤销、确认核销、供应商合并）前遵循 `auto_backup_before_import` 配置触发 `VACUUM INTO @targetPath;` 并紧跟 `PRAGMA integrity_check;` 校验。
- 恢复流程必须保持 6 步安全链：只读校验源备份 → 拷贝到独立 `.tmp` 暂存文件防 `PruneOldBackups` 误删 → 为当前在线库创建 `PreRestoreSafety` 保护快照（并将源路径加入 `protectedFilePath` 豁免）→ `SqliteConnection.ClearAllPools()` + 重试清理 `-wal`/`-shm` + 原子移动替换主库 → 二次完整性校验并重设 `WAL` → 自动触发 `SqliteDatabaseInitializer.InitializeAsync` 补跑增量 Schema 迁移（确保旧版备份恢复后同样完成 2 位小数四舍五入归整）。

## 5. 验证步骤

1. 在 `tests/FinTally.Integration.Tests/SqliteDatabaseIntegrationTests.cs` 或 `AuditRemediationIntegrationTests.cs` 中补充：
   - 迁移幂等测试（连续两次 `InitializeAsync()`）及旧版本升级路径验证；
   - `IDisposable.Dispose()` 中务必先调用 `SqliteConnection.ClearAllPools()` 再删除 `%TEMP%` 测试目录，防止 Windows 文件句柄锁死导致清理失败。
2. 运行集成测试（含 10 万行 SQLite 基准）：
   `dotnet test tests/FinTally.Integration.Tests/FinTally.Integration.Tests.csproj --configuration Release`
