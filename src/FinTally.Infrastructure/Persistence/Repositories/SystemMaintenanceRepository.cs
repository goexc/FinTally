using Dapper;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using Microsoft.Data.Sqlite;

namespace FinTally.Infrastructure.Persistence.Repositories;

/// <summary>
/// 系统管理数据统计与全量业务数据清空仓储。
/// 按外键依赖顺序在单事务内原子清理全部业务表（含已核销锁定记录）、重建 FTS5 索引与触发器、
/// 复位自增序列并写入一条责任审计日志，提交后执行外键一致性校验与 VACUUM 空间回收。
/// 系统参数表（app_settings）与历史热备份文件予以保留。
/// </summary>
public sealed class SystemMaintenanceRepository : ISystemMaintenanceRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public SystemMaintenanceRepository(ISqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<SystemDataStatistics> GetDataStatisticsAsync(CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        StatsRow row = await conn.QuerySingleAsync<StatsRow>(
            new CommandDefinition(
                """
                SELECT
                    (SELECT COUNT(*) FROM suppliers) AS SupplierCount,
                    (SELECT COUNT(*) FROM supplier_aliases) AS SupplierAliasCount,
                    (SELECT COUNT(*) FROM materials) AS MaterialCount,
                    (SELECT COUNT(*) FROM material_price_rules) AS PriceRuleCount,
                    (SELECT COUNT(*) FROM import_batches) AS ImportBatchCount,
                    (SELECT COUNT(*) FROM purchase_vouchers) AS VoucherCount,
                    (SELECT COUNT(*) FROM purchase_items) AS PurchaseItemCount,
                    (SELECT COALESCE(SUM(CASE WHEN is_locked = 1 THEN 1 ELSE 0 END), 0) FROM purchase_items) AS LockedPurchaseItemCount,
                    (SELECT COUNT(*) FROM purchase_calculations) AS CalculationCount,
                    (SELECT COUNT(*) FROM reconciliation_sessions) AS ReconciliationSessionCount,
                    (SELECT COUNT(*) FROM reconciliation_items) AS ReconciliationItemCount,
                    (SELECT COUNT(*) FROM audit_logs) AS AuditLogCount;
                """,
                cancellationToken: ct));

        return new SystemDataStatistics(
            SupplierCount: row.SupplierCount,
            SupplierAliasCount: row.SupplierAliasCount,
            MaterialCount: row.MaterialCount,
            PriceRuleCount: row.PriceRuleCount,
            ImportBatchCount: row.ImportBatchCount,
            VoucherCount: row.VoucherCount,
            PurchaseItemCount: row.PurchaseItemCount,
            LockedPurchaseItemCount: row.LockedPurchaseItemCount,
            CalculationCount: row.CalculationCount,
            ReconciliationSessionCount: row.ReconciliationSessionCount,
            ReconciliationItemCount: row.ReconciliationItemCount,
            AuditLogCount: row.AuditLogCount);
    }

    public async Task ClearAllBusinessDataAsync(
        string auditTargetRef,
        string auditSummary,
        CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            // 1. 临时移除删除触发器，避免大规模清理 purchase_items 时触发逐行 FTS5 写放大
            await conn.ExecuteAsync(
                new CommandDefinition(
                    "DROP TRIGGER IF EXISTS trg_purchase_items_fts_ad;",
                    transaction: tx,
                    cancellationToken: ct));

            // 2. 严格遵循外键依赖顺序（PRAGMA foreign_keys = ON）清理全部业务数据与历史日志
            //    注意：保留 app_settings（系统参数与托盘/备份配置）
            await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    DELETE FROM reconciliation_items;
                    DELETE FROM reconciliation_sessions;
                    DELETE FROM purchase_calculations;
                    DELETE FROM purchase_item_revisions;
                    DELETE FROM purchase_items;
                    DELETE FROM purchase_vouchers;
                    DELETE FROM material_price_rules;
                    DELETE FROM materials;
                    DELETE FROM supplier_aliases;
                    DELETE FROM suppliers;
                    DELETE FROM import_batches;
                    DELETE FROM audit_logs;
                    """,
                    transaction: tx,
                    cancellationToken: ct));

            // 3. 重建并校验 FTS5 全文索引为空索引，随后完整恢复删除触发器
            await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO purchase_items_fts(purchase_items_fts) VALUES('rebuild');
                    INSERT INTO purchase_items_fts(purchase_items_fts) VALUES('integrity-check');

                    CREATE TRIGGER IF NOT EXISTS trg_purchase_items_fts_ad
                    AFTER DELETE ON purchase_items
                    BEGIN
                        INSERT INTO purchase_items_fts(purchase_items_fts, rowid, ref_doc_no, material_name, spec)
                        VALUES ('delete', OLD.id, OLD.ref_doc_no, OLD.material_name, OLD.spec);
                    END;
                    """,
                    transaction: tx,
                    cancellationToken: ct));

            // 4. 复位已清空表的自增主键序列，确保重新导入时 ID 从 1 起步
            int hasSequenceTable = await conn.ExecuteScalarAsync<int>(
                new CommandDefinition(
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'sqlite_sequence';",
                    transaction: tx,
                    cancellationToken: ct));

            if (hasSequenceTable > 0)
            {
                await conn.ExecuteAsync(
                    new CommandDefinition(
                        """
                        DELETE FROM sqlite_sequence
                        WHERE name IN (
                            'import_batches',
                            'suppliers',
                            'supplier_aliases',
                            'materials',
                            'material_price_rules',
                            'purchase_vouchers',
                            'purchase_items',
                            'purchase_item_revisions',
                            'reconciliation_sessions',
                            'reconciliation_items',
                            'audit_logs'
                        );
                        """,
                        transaction: tx,
                        cancellationToken: ct));
            }

            // 5. 写入本次清空操作的唯一责任审计记录
            await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO audit_logs (action_type, target_ref, summary, created_at)
                    VALUES ('SYSTEM_CLEAR_ALL_DATA', @TargetRef, @Summary, @CreatedAt);
                    """,
                    new
                    {
                        TargetRef = auditTargetRef,
                        Summary = auditSummary,
                        CreatedAt = SqliteEnumMapper.NowIso()
                    },
                    transaction: tx,
                    cancellationToken: ct));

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
        finally
        {
            if (ownsTx)
            {
                await tx.DisposeAsync();
            }
        }

        // 6. 事务外执行外键一致性校验与 VACUUM 空间回收（SQLite 要求 VACUUM 在事务外执行）
        if (ownsTx)
        {
            IEnumerable<dynamic> fkViolations = await conn.QueryAsync(
                new CommandDefinition("PRAGMA foreign_key_check;", cancellationToken: ct));
            if (fkViolations.Any())
            {
                throw new InvalidOperationException("清空全部数据后外键一致性检查未通过。");
            }

            await conn.ExecuteAsync(new CommandDefinition("VACUUM;", cancellationToken: ct));
        }
    }

    private sealed class StatsRow
    {
        public long SupplierCount { get; set; }
        public long SupplierAliasCount { get; set; }
        public long MaterialCount { get; set; }
        public long PriceRuleCount { get; set; }
        public long ImportBatchCount { get; set; }
        public long VoucherCount { get; set; }
        public long PurchaseItemCount { get; set; }
        public long LockedPurchaseItemCount { get; set; }
        public long CalculationCount { get; set; }
        public long ReconciliationSessionCount { get; set; }
        public long ReconciliationItemCount { get; set; }
        public long AuditLogCount { get; set; }
    }
}
