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
    public async Task<IReadOnlyDictionary<string, ExistingPurchaseSnapshot>> GetExistingSnapshotsByKeysAsync(
        IReadOnlyCollection<string> businessKeys,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, ExistingPurchaseSnapshot>(StringComparer.Ordinal);
        if (businessKeys.Count == 0)
        {
            return result;
        }

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);

        const int chunkSize = 500;
        foreach (string[] chunk in businessKeys.Distinct(StringComparer.Ordinal).Chunk(chunkSize))
        {
            IEnumerable<ExistingSnapshotRow> rows = await session.Connection.QueryAsync<ExistingSnapshotRow>(
                new CommandDefinition(
                    """
                    SELECT pi.id AS ItemId,
                           pi.business_key AS BusinessKey,
                           pi.content_fingerprint AS ContentFingerprint,
                           pi.is_locked AS IsLocked,
                           ib.batch_no AS BatchNo,
                           pi.quantity_scaled6 AS QuantityScaled6,
                           pi.delivery_weight_scaled6 AS DeliveryWeightScaled6,
                           pv.doc_date AS DocDate,
                           s.canonical_name AS SupplierName
                    FROM purchase_items pi
                    INNER JOIN import_batches ib ON ib.id = pi.import_batch_id
                    INNER JOIN purchase_vouchers pv ON pv.id = pi.voucher_id
                    INNER JOIN suppliers s ON s.id = pv.supplier_id
                    WHERE pi.business_key IN @Keys;
                    """,
                    new { Keys = chunk },
                    transaction: session.Transaction,
                    cancellationToken: ct));

            foreach (ExistingSnapshotRow row in rows)
            {
                result[row.BusinessKey] = new ExistingPurchaseSnapshot(
                    row.ItemId,
                    row.BusinessKey,
                    row.ContentFingerprint,
                    row.IsLocked != 0,
                    row.BatchNo,
                    FinanceMath.FromScaled6(row.QuantityScaled6),
                    FinanceMath.FromScaled6Nullable(row.DeliveryWeightScaled6),
                    string.IsNullOrEmpty(row.DocDate) ? null : SqliteEnumMapper.FromDbDate(row.DocDate),
                    row.SupplierName);
            }
        }

        return result;
    }

    public async Task<(int VoucherCount, int InsertedItems)> BulkInsertVouchersAndItemsAsync(
        IReadOnlyList<(PurchaseVoucher Voucher, IReadOnlyList<PurchaseItem> Items)> vouchersWithItems,
        CancellationToken ct = default)
    {
        if (vouchersWithItems.Count == 0)
        {
            return (0, 0);
        }

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? conn.BeginTransaction(deferred: false);
        try
        {
        await using SqliteCommand findVoucherCmd = conn.CreateCommand();
        findVoucherCmd.Transaction = tx;
        findVoucherCmd.CommandText = "SELECT id FROM purchase_vouchers WHERE doc_no = @docNo;";
        SqliteParameter pFindDocNo = findVoucherCmd.Parameters.Add("@docNo", SqliteType.Text);

        await using SqliteCommand insertVoucherCmd = conn.CreateCommand();
        insertVoucherCmd.Transaction = tx;
        insertVoucherCmd.CommandText = """
            INSERT INTO purchase_vouchers (
                doc_no, doc_date, doc_type, supplier_id, settlement_unit, invoice_no,
                audit_status, maker, auditor, summary, first_batch_id, created_at, updated_at
            ) VALUES (
                @docNo, @docDate, @docType, @supId, @settle, @invNo,
                @audit, @maker, @auditor, @summary, @batchId, @created, @updated
            )
            RETURNING id;
            """;
        SqliteParameter pvDocNo = insertVoucherCmd.Parameters.Add("@docNo", SqliteType.Text);
        SqliteParameter pvDocDate = insertVoucherCmd.Parameters.Add("@docDate", SqliteType.Text);
        SqliteParameter pvDocType = insertVoucherCmd.Parameters.Add("@docType", SqliteType.Text);
        SqliteParameter pvSupId = insertVoucherCmd.Parameters.Add("@supId", SqliteType.Integer);
        SqliteParameter pvSettle = insertVoucherCmd.Parameters.Add("@settle", SqliteType.Text);
        SqliteParameter pvInvNo = insertVoucherCmd.Parameters.Add("@invNo", SqliteType.Text);
        SqliteParameter pvAudit = insertVoucherCmd.Parameters.Add("@audit", SqliteType.Text);
        SqliteParameter pvMaker = insertVoucherCmd.Parameters.Add("@maker", SqliteType.Text);
        SqliteParameter pvAuditor = insertVoucherCmd.Parameters.Add("@auditor", SqliteType.Text);
        SqliteParameter pvSummary = insertVoucherCmd.Parameters.Add("@summary", SqliteType.Text);
        SqliteParameter pvBatchId = insertVoucherCmd.Parameters.Add("@batchId", SqliteType.Integer);
        SqliteParameter pvCreated = insertVoucherCmd.Parameters.Add("@created", SqliteType.Text);
        SqliteParameter pvUpdated = insertVoucherCmd.Parameters.Add("@updated", SqliteType.Text);

        await using SqliteCommand insertItemCmd = conn.CreateCommand();
        insertItemCmd.Transaction = tx;
        insertItemCmd.CommandText = """
            INSERT INTO purchase_items (
                voucher_id, import_batch_id, line_order, source_row_no, warehouse_name,
                material_name, spec, unit, quantity_scaled6, delivery_weight_scaled6, pricing_mode,
                ref_doc_no, ref_year_month, remark, business_key, content_fingerprint,
                calc_status, reconcile_status, is_locked, created_at, updated_at
            ) VALUES (
                @vid, @bid, @lineOrder, @srcRow, @wh,
                @matName, @spec, @unit, @qty, @delW, @pricingMode,
                @refDoc, @refYm, @remark, @bkey, @fp,
                @calcStatus, @reconStatus, @locked, @created, @updated
            );
            """;
        SqliteParameter piVid = insertItemCmd.Parameters.Add("@vid", SqliteType.Integer);
        SqliteParameter piBid = insertItemCmd.Parameters.Add("@bid", SqliteType.Integer);
        SqliteParameter piLineOrder = insertItemCmd.Parameters.Add("@lineOrder", SqliteType.Integer);
        SqliteParameter piSrcRow = insertItemCmd.Parameters.Add("@srcRow", SqliteType.Integer);
        SqliteParameter piWh = insertItemCmd.Parameters.Add("@wh", SqliteType.Text);
        SqliteParameter piMatName = insertItemCmd.Parameters.Add("@matName", SqliteType.Text);
        SqliteParameter piSpec = insertItemCmd.Parameters.Add("@spec", SqliteType.Text);
        SqliteParameter piUnit = insertItemCmd.Parameters.Add("@unit", SqliteType.Text);
        SqliteParameter piQty = insertItemCmd.Parameters.Add("@qty", SqliteType.Integer);
        SqliteParameter piDelW = insertItemCmd.Parameters.Add("@delW", SqliteType.Integer);
        SqliteParameter piPricingMode = insertItemCmd.Parameters.Add("@pricingMode", SqliteType.Text);
        SqliteParameter piRefDoc = insertItemCmd.Parameters.Add("@refDoc", SqliteType.Text);
        SqliteParameter piRefYm = insertItemCmd.Parameters.Add("@refYm", SqliteType.Text);
        SqliteParameter piRemark = insertItemCmd.Parameters.Add("@remark", SqliteType.Text);
        SqliteParameter piBKey = insertItemCmd.Parameters.Add("@bkey", SqliteType.Text);
        SqliteParameter piFp = insertItemCmd.Parameters.Add("@fp", SqliteType.Text);
        SqliteParameter piCalcStatus = insertItemCmd.Parameters.Add("@calcStatus", SqliteType.Text);
        SqliteParameter piReconStatus = insertItemCmd.Parameters.Add("@reconStatus", SqliteType.Text);
        SqliteParameter piLocked = insertItemCmd.Parameters.Add("@locked", SqliteType.Integer);
        SqliteParameter piCreated = insertItemCmd.Parameters.Add("@created", SqliteType.Text);
        SqliteParameter piUpdated = insertItemCmd.Parameters.Add("@updated", SqliteType.Text);

        string now = SqliteEnumMapper.NowIso();
        int voucherCount = 0;
        int insertedItems = 0;
        var voucherIdCache = new Dictionary<string, long>(StringComparer.Ordinal);

        // 大批量入库（>= 5,000 行）在事务内切换单次批量 FTS5 索引构建，避免逐行触发器放大写放大
        int totalIncomingItems = vouchersWithItems.Sum(v => v.Items.Count);
        bool useBulkFtsBuild = totalIncomingItems >= 5_000;
        long maxItemIdBefore = 0;
        if (useBulkFtsBuild)
        {
            maxItemIdBefore = await conn.ExecuteScalarAsync<long>(
                new CommandDefinition("SELECT COALESCE(MAX(id), 0) FROM purchase_items;", transaction: tx, cancellationToken: ct));
            await conn.ExecuteAsync(
                new CommandDefinition("DROP TRIGGER IF EXISTS trg_purchase_items_fts_ai;", transaction: tx, cancellationToken: ct));
        }

        foreach ((PurchaseVoucher voucher, IReadOnlyList<PurchaseItem> items) in vouchersWithItems)
        {
            ct.ThrowIfCancellationRequested();
            if (items.Count == 0)
            {
                continue;
            }

            string docNoKey = TextNormalizer.NormalizeKeySegment(voucher.DocNo);
            if (!voucherIdCache.TryGetValue(docNoKey, out long voucherId))
            {
                pFindDocNo.Value = docNoKey;
                object? found = await findVoucherCmd.ExecuteScalarAsync(ct);
                if (found is long existingId)
                {
                    voucherId = existingId;
                }
                else
                {
                    pvDocNo.Value = docNoKey;
                    pvDocDate.Value = SqliteEnumMapper.ToDbDate(voucher.DocDate);
                    pvDocType.Value = (object?)voucher.DocType ?? DBNull.Value;
                    pvSupId.Value = voucher.SupplierId;
                    pvSettle.Value = (object?)voucher.SettlementUnit ?? DBNull.Value;
                    pvInvNo.Value = (object?)voucher.InvoiceNo ?? DBNull.Value;
                    pvAudit.Value = (object?)voucher.AuditStatus ?? DBNull.Value;
                    pvMaker.Value = (object?)voucher.Maker ?? DBNull.Value;
                    pvAuditor.Value = (object?)voucher.Auditor ?? DBNull.Value;
                    pvSummary.Value = (object?)voucher.Summary ?? DBNull.Value;
                    pvBatchId.Value = voucher.FirstBatchId;
                    pvCreated.Value = string.IsNullOrEmpty(voucher.CreatedAt) ? now : voucher.CreatedAt;
                    pvUpdated.Value = string.IsNullOrEmpty(voucher.UpdatedAt) ? now : voucher.UpdatedAt;

                    voucherId = (long)(await insertVoucherCmd.ExecuteScalarAsync(ct))!;
                    voucherCount++;
                }

                voucherIdCache[docNoKey] = voucherId;
            }

            voucher.Id = voucherId;

            foreach (PurchaseItem item in items)
            {
                item.VoucherId = voucherId;

                piVid.Value = voucherId;
                piBid.Value = item.ImportBatchId;
                piLineOrder.Value = item.LineOrder;
                piSrcRow.Value = item.SourceRowNo;
                piWh.Value = (object?)item.WarehouseName ?? DBNull.Value;
                piMatName.Value = item.MaterialName;
                piSpec.Value = item.Spec;
                piUnit.Value = item.Unit;
                piQty.Value = FinanceMath.ToScaled6(item.Quantity);
                piDelW.Value = item.DeliveryWeight.HasValue
                    ? FinanceMath.ToScaled6(item.DeliveryWeight.Value)
                    : DBNull.Value;
                piPricingMode.Value = item.PricingMode.HasValue
                    ? SqliteEnumMapper.ToDb(item.PricingMode.Value)
                    : DBNull.Value;
                piRefDoc.Value = item.RefDocNo;
                piRefYm.Value = (object?)item.RefYearMonth ?? DBNull.Value;
                piRemark.Value = (object?)item.Remark ?? DBNull.Value;
                piBKey.Value = item.BusinessKey;
                piFp.Value = item.ContentFingerprint;
                piCalcStatus.Value = SqliteEnumMapper.ToDb(item.CalcStatus);
                piReconStatus.Value = SqliteEnumMapper.ToDb(item.ReconcileStatus);
                piLocked.Value = item.IsLocked ? 1 : 0;
                piCreated.Value = string.IsNullOrEmpty(item.CreatedAt) ? now : item.CreatedAt;
                piUpdated.Value = string.IsNullOrEmpty(item.UpdatedAt) ? now : item.UpdatedAt;

                insertedItems += await insertItemCmd.ExecuteNonQueryAsync(ct);
            }
        }

        if (useBulkFtsBuild)
        {
            await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO purchase_items_fts(rowid, ref_doc_no, material_name, spec)
                    SELECT id, ref_doc_no, material_name, spec
                    FROM purchase_items
                    WHERE id > @MaxIdBefore;

                    CREATE TRIGGER IF NOT EXISTS trg_purchase_items_fts_ai
                    AFTER INSERT ON purchase_items
                    BEGIN
                        INSERT INTO purchase_items_fts(rowid, ref_doc_no, material_name, spec)
                        VALUES (NEW.id, NEW.ref_doc_no, NEW.material_name, NEW.spec);
                    END;
                    """,
                    new { MaxIdBefore = maxItemIdBefore },
                    tx,
                    cancellationToken: ct));
        }

        if (ownsTx) await tx.CommitAsync(ct);
        return (voucherCount, insertedItems);
        }
        catch
        {
            if (ownsTx) await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
        finally
        {
            if (ownsTx) await tx.DisposeAsync();
        }
    }

    public async Task<int> ApplyConflictOverwritesAsync(
        IReadOnlyList<(long ItemId, PurchaseItem UpdatedItem)> overwrites,
        CancellationToken ct = default)
    {
        if (overwrites.Count == 0)
        {
            return 0;
        }

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? conn.BeginTransaction(deferred: false);
        try
        {
            // 覆盖前先记录历史快照到 purchase_item_revisions，保证撤销新批次时可完整还原旧值而不误删原批次数据 (P0-2)
            await using SqliteCommand snapshotCmd = conn.CreateCommand();
            snapshotCmd.Transaction = tx;
            snapshotCmd.CommandText = """
                INSERT INTO purchase_item_revisions (
                    purchase_item_id, overwritten_by_batch_id, prev_last_updated_batch_id,
                    prev_warehouse_name, prev_unit, prev_quantity_scaled6, prev_delivery_weight_scaled6,
                    prev_pricing_mode, prev_ref_year_month, prev_remark, prev_content_fingerprint, overwritten_at
                )
                SELECT id, @newBid, last_updated_batch_id,
                       warehouse_name, unit, quantity_scaled6, delivery_weight_scaled6,
                       pricing_mode, ref_year_month, remark, content_fingerprint, @overwrittenAt
                FROM purchase_items
                WHERE id = @itemId AND is_locked = 0;
                """;
            SqliteParameter sNewBid = snapshotCmd.Parameters.Add("@newBid", SqliteType.Integer);
            SqliteParameter sAt = snapshotCmd.Parameters.Add("@overwrittenAt", SqliteType.Text);
            SqliteParameter sItemId = snapshotCmd.Parameters.Add("@itemId", SqliteType.Integer);

            // 保留原始 import_batch_id（创建批次），仅更新 last_updated_batch_id
            await using SqliteCommand updateCmd = conn.CreateCommand();
            updateCmd.Transaction = tx;
            updateCmd.CommandText = """
                UPDATE purchase_items
                SET last_updated_batch_id = @bid,
                    warehouse_name = @wh,
                    unit = @unit,
                    quantity_scaled6 = @qty,
                    delivery_weight_scaled6 = @delW,
                    pricing_mode = @pricingMode,
                    ref_year_month = @refYm,
                    remark = @remark,
                    content_fingerprint = @fp,
                    calc_status = 'PENDING',
                    reconcile_status = 'UNRECONCILED',
                    updated_at = @updatedAt
                WHERE id = @itemId AND is_locked = 0;
                """;

            SqliteParameter pBid = updateCmd.Parameters.Add("@bid", SqliteType.Integer);
            SqliteParameter pWh = updateCmd.Parameters.Add("@wh", SqliteType.Text);
            SqliteParameter pUnit = updateCmd.Parameters.Add("@unit", SqliteType.Text);
            SqliteParameter pQty = updateCmd.Parameters.Add("@qty", SqliteType.Integer);
            SqliteParameter pDelW = updateCmd.Parameters.Add("@delW", SqliteType.Integer);
            SqliteParameter pPricingMode = updateCmd.Parameters.Add("@pricingMode", SqliteType.Text);
            SqliteParameter pRefYm = updateCmd.Parameters.Add("@refYm", SqliteType.Text);
            SqliteParameter pRemark = updateCmd.Parameters.Add("@remark", SqliteType.Text);
            SqliteParameter pFp = updateCmd.Parameters.Add("@fp", SqliteType.Text);
            SqliteParameter pUpdatedAt = updateCmd.Parameters.Add("@updatedAt", SqliteType.Text);
            SqliteParameter pItemId = updateCmd.Parameters.Add("@itemId", SqliteType.Integer);

            await using SqliteCommand deleteCalcCmd = conn.CreateCommand();
            deleteCalcCmd.Transaction = tx;
            deleteCalcCmd.CommandText = "DELETE FROM purchase_calculations WHERE purchase_item_id = @itemId;";
            SqliteParameter dItemId = deleteCalcCmd.Parameters.Add("@itemId", SqliteType.Integer);

            string now = SqliteEnumMapper.NowIso();
            int affected = 0;

            foreach ((long itemId, PurchaseItem item) in overwrites)
            {
                ct.ThrowIfCancellationRequested();

                sNewBid.Value = item.ImportBatchId;
                sAt.Value = now;
                sItemId.Value = itemId;
                int snapRows = await snapshotCmd.ExecuteNonQueryAsync(ct);
                if (snapRows == 0)
                {
                    continue;
                }

                pBid.Value = item.ImportBatchId;
                pWh.Value = (object?)item.WarehouseName ?? DBNull.Value;
                pUnit.Value = item.Unit;
                pQty.Value = FinanceMath.ToScaled6(item.Quantity);
                pDelW.Value = item.DeliveryWeight.HasValue ? FinanceMath.ToScaled6(item.DeliveryWeight.Value) : DBNull.Value;
                pPricingMode.Value = item.PricingMode.HasValue ? SqliteEnumMapper.ToDb(item.PricingMode.Value) : DBNull.Value;
                pRefYm.Value = (object?)item.RefYearMonth ?? DBNull.Value;
                pRemark.Value = (object?)item.Remark ?? DBNull.Value;
                pFp.Value = item.ContentFingerprint;
                pUpdatedAt.Value = now;
                pItemId.Value = itemId;

                int rows = await updateCmd.ExecuteNonQueryAsync(ct);
                if (rows > 0)
                {
                    dItemId.Value = itemId;
                    await deleteCalcCmd.ExecuteNonQueryAsync(ct);
                    affected++;
                }
            }

            if (ownsTx) await tx.CommitAsync(ct);
            return affected;
        }
        catch
        {
            if (ownsTx) await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
        finally
        {
            if (ownsTx) await tx.DisposeAsync();
        }
    }

}
