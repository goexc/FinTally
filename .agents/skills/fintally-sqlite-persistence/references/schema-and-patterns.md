# FinTally SQLite Schema 与仓储实现参考

## 1. 核心数据表清单（Schema v4）

| 表名 | 核心职责 | 关键唯一约束 / 索引 |
| :--- | :--- | :--- |
| `import_batches` | 采购/物料导入批次台账 | `UNIQUE(batch_no)`、`idx_batches_sha256(batch_type, file_sha256, status)` |
| `suppliers` | 供应商标准主档 | `UNIQUE(canonical_name)`、`UNIQUE(supplier_code)` |
| `supplier_aliases` | 供应商简称 ↔ 全称别名 | `UNIQUE(alias_name)`，`ON DELETE CASCADE` |
| `materials` | 物料规格主档 | `UNIQUE(spec_code)`（规格为空时为 `NAME:{品名}`） |
| `material_price_rules` | 价格有效区间规则 | `idx_price_lookup(supplier_id, material_id, is_voided, effective_from, effective_to)` |
| `purchase_vouchers` | 采购开单单据头 | `UNIQUE(doc_no)`、`idx_vouchers_supplier_date(supplier_id, doc_date)` |
| `purchase_items` | 采购开单明细行 | `UNIQUE(business_key)`、`idx_items_reconcile_status`、`last_updated_batch_id`、`pricing_mode` |
| `purchase_items_fts` | FTS5 trigram 虚拟表 | `content='purchase_items', tokenize='trigram'`，3 个维护触发器 `ai/ad/au` |
| `purchase_item_revisions` | 冲突覆盖历史快照 | `idx_revisions_batch(overwritten_by_batch_id, purchase_item_id)` |
| `purchase_calculations` | 不可变核算结果快照 | `PRIMARY KEY(purchase_item_id)`，`ON DELETE CASCADE` |
| `reconciliation_sessions` | 供应商对账会话摘要 | `UNIQUE(session_no)` |
| `reconciliation_items` | 对账逐行差异底稿 | `idx_recon_items_session(session_id, match_status)` |
| `audit_logs` | 关键操作审计日志 | 按时间倒序查询 |
| `app_settings` | 系统参数 KV | `tolerance_amount_scaled4`、`auto_backup_before_import`、`max_backup_retention` |

## 2. 新增 Migration 模板（`SqliteDatabaseInitializer.cs`）

```csharp
public const int CurrentSchemaVersion = 5; // 原值 + 1

// 在 InitializeAsync 事务末尾追加：
if (currentVersion < 5)
{
    await conn.ExecuteAsync(MigrationV5Sql, transaction: tx);
    await conn.ExecuteAsync("PRAGMA user_version = 5;", transaction: tx);
}
```

> 注意：SQLite 不支持直接在 `ALTER TABLE` 修改已有列的 `CHECK` 约束；若确需扩展已有列 `CHECK` 枚举，需采用「建新表 → 拷贝数据 → 删旧表 → `ALTER TABLE RENAME` → 重建索引与触发器」的标准重构流程（并在事务外确认 `PRAGMA foreign_key_check;`）。

## 3. 仓储环境事务模板

```csharp
await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
SqliteConnection conn = session.Connection;
bool ownsTx = session.Transaction is null;
SqliteTransaction tx = session.Transaction ?? (SqliteTransaction)await conn.BeginTransactionAsync(ct);
try
{
    // 所有 SQL 均传入 transaction: tx
    if (ownsTx)
    {
        await tx.CommitAsync(ct);
    }
}
catch
{
    if (ownsTx)
    {
        await tx.RollbackAsync(CancellationToken.None);
    }
    throw;
}
```

## 4. 数据库枚举文本对照（`SqliteEnumMapper`）

- `BatchType`: `PURCHASE` | `MATERIAL`
- `BatchStatus`: `ACTIVE` | `REVERTED`
- `PricingMode`: `WEIGHT_CAPPED_KG` | `FIXED_UNIT_PRICE`
- `CalcStatus`: `PENDING` | `CALCULATED` | `MISSING_MATERIAL` | `MISSING_PRICE` | `MISSING_WEIGHT` | `NO_VALID_PRICE` | `CONFLICT_PRICE`
- `PriceMatchSource`: `REF_DOC_MONTH` | `DOC_DATE` | `MANUAL`
- `ReconcileStatus`: `UNRECONCILED` | `MATCHED` | `MATCHED_TOLERANCE` | `DISCREPANCY`
- `ReconcileMatchType`: `EXACT_KEY` | `FALLBACK_KEY` | `UNMATCHED`
- `ReconcileMatchStatus`: `MATCHED` | `MATCHED_TOLERANCE` | `QTY_DIFF` | `WEIGHT_DIFF` | `DEVIATION_DIFF` | `PRICE_OR_AMOUNT_DIFF` | `SUPPLIER_ONLY` | `INTERNAL_ONLY` | `DUPLICATE_IN_FILE`
- `ReconciliationSessionStatus`: `DRAFT` | `CONFIRMED`
