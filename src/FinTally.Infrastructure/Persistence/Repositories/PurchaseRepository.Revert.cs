using System.Globalization;
using System.Text;
using Dapper;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Engines;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;
using Microsoft.Data.Sqlite;

namespace FinTally.Infrastructure.Persistence.Repositories;

public sealed partial class PurchaseRepository : IPurchaseRepository
{
    public async Task<bool> CanRevertBatchAsync(long batchId, CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        long lockedCount = await session.Connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                SELECT COUNT(*)
                FROM purchase_items pi
                WHERE pi.is_locked = 1
                  AND (
                      pi.import_batch_id = @BatchId
                      OR pi.last_updated_batch_id = @BatchId
                      OR EXISTS (
                          SELECT 1 FROM purchase_item_revisions r
                          WHERE r.purchase_item_id = pi.id AND r.overwritten_by_batch_id = @BatchId
                      )
                  );
                """,
                new { BatchId = batchId },
                transaction: session.Transaction,
                cancellationToken: ct));

        if (lockedCount > 0) return false;

        long newerRevisionCount = await session.Connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                SELECT COUNT(*)
                FROM purchase_item_revisions r
                WHERE (
                    r.purchase_item_id IN (SELECT id FROM purchase_items WHERE import_batch_id = @BatchId)
                    AND r.overwritten_by_batch_id != @BatchId
                )
                OR EXISTS (
                    SELECT 1 FROM purchase_item_revisions r2
                    WHERE r2.purchase_item_id = r.purchase_item_id
                      AND r.overwritten_by_batch_id = @BatchId
                      AND r2.id > r.id
                );
                """,
                new { BatchId = batchId },
                transaction: session.Transaction,
                cancellationToken: ct));

        return newerRevisionCount == 0;
    }

    public async Task<int> RevertBatchItemsAsync(long batchId, CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? conn.BeginTransaction(deferred: false);
        try
        {
            string? batchStatus = await conn.ExecuteScalarAsync<string?>(
                new CommandDefinition("SELECT status FROM import_batches WHERE id = @BatchId;", new { BatchId = batchId }, transaction: tx, cancellationToken: ct));
            if (batchStatus is null)
            {
                throw new InvalidOperationException("指定的采购导入批次不存在。");
            }

            if (!string.Equals(batchStatus, "ACTIVE", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("该采购导入批次已撤销，无需重复操作。");
            }

            long lockedCount = await conn.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    """
                    SELECT COUNT(*)
                    FROM purchase_items pi
                    WHERE pi.is_locked = 1
                      AND (
                          pi.import_batch_id = @BatchId
                          OR pi.last_updated_batch_id = @BatchId
                          OR EXISTS (
                              SELECT 1 FROM purchase_item_revisions r
                              WHERE r.purchase_item_id = pi.id AND r.overwritten_by_batch_id = @BatchId
                          )
                      );
                    """,
                    new { BatchId = batchId },
                    transaction: tx,
                    cancellationToken: ct));
            if (lockedCount > 0)
            {
                throw new InvalidOperationException("该批次创建或覆盖的明细中存在已核销锁定记录，禁止撤销整批导入。");
            }

            long newerRevisionCount = await conn.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    """
                    SELECT COUNT(*)
                    FROM purchase_item_revisions r
                    WHERE (
                        r.purchase_item_id IN (SELECT id FROM purchase_items WHERE import_batch_id = @BatchId)
                        AND r.overwritten_by_batch_id != @BatchId
                    )
                    OR EXISTS (
                        SELECT 1 FROM purchase_item_revisions r2
                        WHERE r2.purchase_item_id = r.purchase_item_id
                          AND r.overwritten_by_batch_id = @BatchId
                          AND r2.id > r.id
                    );
                    """,
                    new { BatchId = batchId },
                    transaction: tx,
                    cancellationToken: ct));
            if (newerRevisionCount > 0)
            {
                throw new InvalidOperationException("该批次中的明细已被后续批次冲突覆盖，请先按导入逆序撤销后续批次。");
            }

            string now = SqliteEnumMapper.NowIso();

            // 1. 还原被该批次冲突覆盖过的历史记录，并严格分离 UPDATE 与 DELETE
            var revisions = (await conn.QueryAsync<ItemRevisionRow>(
                new CommandDefinition(
                    """
                    SELECT id AS RevisionId,
                           purchase_item_id AS PurchaseItemId,
                           prev_last_updated_batch_id AS PrevLastUpdatedBatchId,
                           prev_warehouse_name AS PrevWarehouseName,
                           prev_unit AS PrevUnit,
                           prev_quantity_scaled6 AS PrevQuantityScaled6,
                           prev_delivery_weight_scaled6 AS PrevDeliveryWeightScaled6,
                           prev_pricing_mode AS PrevPricingMode,
                           prev_ref_year_month AS PrevRefYearMonth,
                           prev_remark AS PrevRemark,
                           prev_content_fingerprint AS PrevContentFingerprint
                    FROM purchase_item_revisions
                    WHERE overwritten_by_batch_id = @BatchId
                    ORDER BY id DESC;
                    """,
                    new { BatchId = batchId },
                    transaction: tx,
                    cancellationToken: ct))).ToList();

            foreach (ItemRevisionRow rev in revisions)
            {
                int restored = await conn.ExecuteAsync(
                    new CommandDefinition(
                        """
                        UPDATE purchase_items
                        SET last_updated_batch_id = @PrevLastUpdatedBatchId,
                            warehouse_name = @PrevWarehouseName,
                            unit = @PrevUnit,
                            quantity_scaled6 = @PrevQuantityScaled6,
                            delivery_weight_scaled6 = @PrevDeliveryWeightScaled6,
                            pricing_mode = @PrevPricingMode,
                            ref_year_month = @PrevRefYearMonth,
                            remark = @PrevRemark,
                            content_fingerprint = @PrevContentFingerprint,
                            calc_status = 'PENDING',
                            reconcile_status = 'UNRECONCILED',
                            updated_at = @Now
                        WHERE id = @PurchaseItemId AND is_locked = 0;
                        """,
                        new
                        {
                            rev.PrevLastUpdatedBatchId,
                            rev.PrevWarehouseName,
                            rev.PrevUnit,
                            rev.PrevQuantityScaled6,
                            rev.PrevDeliveryWeightScaled6,
                            rev.PrevPricingMode,
                            rev.PrevRefYearMonth,
                            rev.PrevRemark,
                            rev.PrevContentFingerprint,
                            Now = now,
                            rev.PurchaseItemId
                        },
                        transaction: tx,
                        cancellationToken: ct));

                if (restored > 0)
                {
                    await conn.ExecuteAsync(
                        new CommandDefinition(
                            "DELETE FROM purchase_calculations WHERE purchase_item_id = @PurchaseItemId;",
                            new { rev.PurchaseItemId },
                            transaction: tx,
                            cancellationToken: ct));
                }

                await conn.ExecuteAsync(
                    new CommandDefinition(
                        "DELETE FROM purchase_item_revisions WHERE id = @RevisionId;",
                        new { rev.RevisionId },
                        transaction: tx,
                        cancellationToken: ct));
            }

            // 2. 记录受影响单据并解除草稿对账明细外键引用，再安全删除明细
            var affectedVoucherIds = (await conn.QueryAsync<long>(
                new CommandDefinition(
                    "SELECT DISTINCT voucher_id FROM purchase_items WHERE import_batch_id = @BatchId AND is_locked = 0;",
                    new { BatchId = batchId },
                    transaction: tx,
                    cancellationToken: ct))).ToList();

            await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    UPDATE reconciliation_items
                    SET purchase_item_id = NULL
                    WHERE purchase_item_id IN (SELECT id FROM purchase_items WHERE import_batch_id = @BatchId AND is_locked = 0);
                    """,
                    new { BatchId = batchId },
                    transaction: tx,
                    cancellationToken: ct));

            int deleted = await conn.ExecuteAsync(
                new CommandDefinition(
                    "DELETE FROM purchase_items WHERE import_batch_id = @BatchId AND is_locked = 0;",
                    new { BatchId = batchId },
                    transaction: tx,
                    cancellationToken: ct));

            // 3. 仅针对受影响单据清理已无任何明细行的孤儿单据头
            foreach (long[] chunk in affectedVoucherIds.Chunk(500))
            {
                await conn.ExecuteAsync(
                    new CommandDefinition(
                        """
                        DELETE FROM purchase_vouchers
                        WHERE id IN @Ids
                          AND NOT EXISTS (SELECT 1 FROM purchase_items pi WHERE pi.voucher_id = purchase_vouchers.id);
                        """,
                        new { Ids = chunk },
                        transaction: tx,
                        cancellationToken: ct));
            }

            await conn.ExecuteAsync(
                new CommandDefinition(
                    "UPDATE import_batches SET status = 'REVERTED' WHERE id = @BatchId;",
                    new { BatchId = batchId },
                    transaction: tx,
                    cancellationToken: ct));

            if (ownsTx) await tx.CommitAsync(ct);
            return deleted;
        }
        catch
        {
            if (ownsTx) { try { await tx.RollbackAsync(CancellationToken.None); } catch { } }
            throw;
        }
        finally
        {
            if (ownsTx) await tx.DisposeAsync();
        }
    }

    private sealed class ItemRevisionRow
    {
        public long RevisionId { get; set; }
        public long PurchaseItemId { get; set; }
        public long? PrevLastUpdatedBatchId { get; set; }
        public string? PrevWarehouseName { get; set; }
        public string PrevUnit { get; set; } = "件";
        public long PrevQuantityScaled6 { get; set; }
        public long? PrevDeliveryWeightScaled6 { get; set; }
        public string? PrevPricingMode { get; set; }
        public string? PrevRefYearMonth { get; set; }
        public string? PrevRemark { get; set; }
        public string PrevContentFingerprint { get; set; } = string.Empty;
    }

}
