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

public sealed class PurchaseRepository : IPurchaseRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public PurchaseRepository(ISqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<IReadOnlyDictionary<string, ExistingPurchaseSnapshot>> GetExistingSnapshotsByKeysAsync(
        IReadOnlyCollection<string> businessKeys,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, ExistingPurchaseSnapshot>(StringComparer.Ordinal);
        if (businessKeys.Count == 0)
        {
            return result;
        }

        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        const int chunkSize = 500;
        foreach (string[] chunk in businessKeys.Distinct(StringComparer.Ordinal).Chunk(chunkSize))
        {
            IEnumerable<ExistingSnapshotRow> rows = await conn.QueryAsync<ExistingSnapshotRow>(
                new CommandDefinition(
                    """
                    SELECT pi.id AS ItemId,
                           pi.business_key AS BusinessKey,
                           pi.content_fingerprint AS ContentFingerprint,
                           pi.is_locked AS IsLocked,
                           ib.batch_no AS BatchNo,
                           pi.quantity_scaled6 AS QuantityScaled6,
                           pi.delivery_weight_scaled6 AS DeliveryWeightScaled6
                    FROM purchase_items pi
                    INNER JOIN import_batches ib ON ib.id = pi.import_batch_id
                    WHERE pi.business_key IN @Keys;
                    """,
                    new { Keys = chunk },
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
                    FinanceMath.FromScaled6Nullable(row.DeliveryWeightScaled6));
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
        SqliteTransaction tx = session.Transaction ?? (SqliteTransaction)await conn.BeginTransactionAsync(ct);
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
        SqliteTransaction tx = session.Transaction ?? (SqliteTransaction)await conn.BeginTransactionAsync(ct);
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

    public async Task<int> SaveCalculationsBatchAsync(
        IReadOnlyList<(long ItemId, CalcStatus Status, PurchaseCalculation? Calculation)> updates,
        CancellationToken ct = default)
    {
        if (updates.Count == 0)
        {
            return 0;
        }

        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        await using SqliteCommand upsertCalcCmd = conn.CreateCommand();
        upsertCalcCmd.Transaction = tx;
        upsertCalcCmd.CommandText = """
            INSERT INTO purchase_calculations (
                purchase_item_id, price_rule_id, price_match_source, price_match_key,
                applied_pricing_mode, applied_drawing_weight_scaled6, billable_unit_weight_scaled6,
                unit_weight_deviation_scaled6, is_overweight_capped, applied_unit_price_scaled6,
                computed_unit_price_exact, applied_tax_rate_scaled6,
                net_amount_scaled4, tax_amount_scaled4, gross_amount_scaled4, calculated_at
            ) VALUES (
                @itemId, @ruleId, @src, @key,
                @mode, @drawW, @billW,
                @devW, @capped, @price,
                @exactPrice, @taxRate,
                @net, @tax, @gross, @calcAt
            )
            ON CONFLICT(purchase_item_id) DO UPDATE SET
                price_rule_id = excluded.price_rule_id,
                price_match_source = excluded.price_match_source,
                price_match_key = excluded.price_match_key,
                applied_pricing_mode = excluded.applied_pricing_mode,
                applied_drawing_weight_scaled6 = excluded.applied_drawing_weight_scaled6,
                billable_unit_weight_scaled6 = excluded.billable_unit_weight_scaled6,
                unit_weight_deviation_scaled6 = excluded.unit_weight_deviation_scaled6,
                is_overweight_capped = excluded.is_overweight_capped,
                applied_unit_price_scaled6 = excluded.applied_unit_price_scaled6,
                computed_unit_price_exact = excluded.computed_unit_price_exact,
                applied_tax_rate_scaled6 = excluded.applied_tax_rate_scaled6,
                net_amount_scaled4 = excluded.net_amount_scaled4,
                tax_amount_scaled4 = excluded.tax_amount_scaled4,
                gross_amount_scaled4 = excluded.gross_amount_scaled4,
                calculated_at = excluded.calculated_at;
            """;

        SqliteParameter cItemId = upsertCalcCmd.Parameters.Add("@itemId", SqliteType.Integer);
        SqliteParameter cRuleId = upsertCalcCmd.Parameters.Add("@ruleId", SqliteType.Integer);
        SqliteParameter cSrc = upsertCalcCmd.Parameters.Add("@src", SqliteType.Text);
        SqliteParameter cKey = upsertCalcCmd.Parameters.Add("@key", SqliteType.Text);
        SqliteParameter cMode = upsertCalcCmd.Parameters.Add("@mode", SqliteType.Text);
        SqliteParameter cDrawW = upsertCalcCmd.Parameters.Add("@drawW", SqliteType.Integer);
        SqliteParameter cBillW = upsertCalcCmd.Parameters.Add("@billW", SqliteType.Integer);
        SqliteParameter cDevW = upsertCalcCmd.Parameters.Add("@devW", SqliteType.Integer);
        SqliteParameter cCapped = upsertCalcCmd.Parameters.Add("@capped", SqliteType.Integer);
        SqliteParameter cPrice = upsertCalcCmd.Parameters.Add("@price", SqliteType.Integer);
        SqliteParameter cExactPrice = upsertCalcCmd.Parameters.Add("@exactPrice", SqliteType.Text);
        SqliteParameter cTaxRate = upsertCalcCmd.Parameters.Add("@taxRate", SqliteType.Integer);
        SqliteParameter cNet = upsertCalcCmd.Parameters.Add("@net", SqliteType.Integer);
        SqliteParameter cTax = upsertCalcCmd.Parameters.Add("@tax", SqliteType.Integer);
        SqliteParameter cGross = upsertCalcCmd.Parameters.Add("@gross", SqliteType.Integer);
        SqliteParameter cCalcAt = upsertCalcCmd.Parameters.Add("@calcAt", SqliteType.Text);

        await using SqliteCommand deleteCalcCmd = conn.CreateCommand();
        deleteCalcCmd.Transaction = tx;
        deleteCalcCmd.CommandText = "DELETE FROM purchase_calculations WHERE purchase_item_id = @itemId;";
        SqliteParameter dItemId = deleteCalcCmd.Parameters.Add("@itemId", SqliteType.Integer);

        await using SqliteCommand updateStatusCmd = conn.CreateCommand();
        updateStatusCmd.Transaction = tx;
        updateStatusCmd.CommandText = """
            UPDATE purchase_items
            SET calc_status = @status, updated_at = @updatedAt
            WHERE id = @itemId AND is_locked = 0;
            """;
        SqliteParameter uStatus = updateStatusCmd.Parameters.Add("@status", SqliteType.Text);
        SqliteParameter uUpdatedAt = updateStatusCmd.Parameters.Add("@updatedAt", SqliteType.Text);
        SqliteParameter uItemId = updateStatusCmd.Parameters.Add("@itemId", SqliteType.Integer);

        string now = SqliteEnumMapper.NowIso();
        int updated = 0;

        foreach ((long itemId, CalcStatus status, PurchaseCalculation? calc) in updates)
        {
            ct.ThrowIfCancellationRequested();

            uStatus.Value = SqliteEnumMapper.ToDb(status);
            uUpdatedAt.Value = now;
            uItemId.Value = itemId;
            int rows = await updateStatusCmd.ExecuteNonQueryAsync(ct);
            if (rows == 0)
            {
                // 已锁定记录跳过保护
                continue;
            }

            if (status == CalcStatus.Calculated && calc is not null)
            {
                cItemId.Value = itemId;
                cRuleId.Value = calc.PriceRuleId;
                cSrc.Value = SqliteEnumMapper.ToDb(calc.PriceMatchSource);
                cKey.Value = calc.PriceMatchKey;
                cMode.Value = SqliteEnumMapper.ToDb(calc.AppliedPricingMode);
                cDrawW.Value = FinanceMath.ToScaled6(calc.AppliedDrawingWeight);
                cBillW.Value = FinanceMath.ToScaled6(calc.BillableUnitWeight);
                cDevW.Value = calc.UnitWeightDeviation.HasValue
                    ? FinanceMath.ToScaled6(calc.UnitWeightDeviation.Value)
                    : DBNull.Value;
                cCapped.Value = calc.IsOverweightCapped ? 1 : 0;
                cPrice.Value = FinanceMath.ToScaled6(calc.AppliedUnitPrice);
                cExactPrice.Value = calc.ComputedUnitPriceExact;
                cTaxRate.Value = FinanceMath.ToScaled6TaxRate(calc.AppliedTaxRate);
                cNet.Value = FinanceMath.ToScaled4(calc.NetAmount);
                cTax.Value = FinanceMath.ToScaled4(calc.TaxAmount);
                cGross.Value = FinanceMath.ToScaled4(calc.GrossAmount);
                cCalcAt.Value = string.IsNullOrEmpty(calc.CalculatedAt) ? now : calc.CalculatedAt;

                await upsertCalcCmd.ExecuteNonQueryAsync(ct);
            }
            else
            {
                dItemId.Value = itemId;
                await deleteCalcCmd.ExecuteNonQueryAsync(ct);
            }

            updated++;
        }

        await tx.CommitAsync(ct);
        return updated;
    }

    public async Task<IReadOnlyList<PurchaseDetailView>> QueryDetailsAsync(
        PurchaseQueryFilter filter,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        (string whereClause, DynamicParameters parameters) = BuildWhereClause(filter);
        parameters.Add("Limit", filter.Limit);
        parameters.Add("Offset", filter.Offset);

        string sql = $"""
            SELECT pi.id AS PurchaseItemId,
                   pv.id AS VoucherId,
                   pv.doc_no AS DocNo,
                   pv.doc_date AS DocDate,
                   pv.doc_type AS DocType,
                   s.canonical_name AS SupplierName,
                   pv.invoice_no AS InvoiceNo,
                   pi.warehouse_name AS WarehouseName,
                   pi.material_name AS MaterialName,
                   pi.spec AS Spec,
                   pi.unit AS Unit,
                   pi.quantity_scaled6 AS QuantityScaled6,
                   pi.delivery_weight_scaled6 AS DeliveryWeightScaled6,
                   pi.pricing_mode AS ItemPricingMode,
                   pi.remark AS Remark,
                   pi.ref_doc_no AS RefDocNo,
                   pi.ref_year_month AS RefYearMonth,
                   pi.calc_status AS CalcStatus,
                   pi.reconcile_status AS ReconcileStatus,
                   pi.is_locked AS IsLocked,
                   pc.applied_pricing_mode AS AppliedPricingMode,
                   pc.applied_drawing_weight_scaled6 AS AppliedDrawingWeightScaled6,
                   pc.unit_weight_deviation_scaled6 AS UnitWeightDeviationScaled6,
                   COALESCE(pc.is_overweight_capped, 0) AS IsOverweightCapped,
                   pc.applied_unit_price_scaled6 AS AppliedUnitPriceScaled6,
                   pc.computed_unit_price_exact AS ComputedUnitPriceExact,
                   pc.applied_tax_rate_scaled6 AS AppliedTaxRateScaled6,
                   pc.net_amount_scaled4 AS NetAmountScaled4,
                   pc.tax_amount_scaled4 AS TaxAmountScaled4,
                   pc.gross_amount_scaled4 AS GrossAmountScaled4
            FROM purchase_items pi
            INNER JOIN purchase_vouchers pv ON pv.id = pi.voucher_id
            INNER JOIN suppliers s ON s.id = pv.supplier_id
            LEFT JOIN purchase_calculations pc ON pc.purchase_item_id = pi.id
            {whereClause}
            ORDER BY pv.doc_date DESC, pv.doc_no DESC, pi.line_order ASC
            LIMIT @Limit OFFSET @Offset;
            """;

        IEnumerable<DetailQueryRow> rows = await conn.QueryAsync<DetailQueryRow>(
            new CommandDefinition(sql, parameters, cancellationToken: ct));

        return rows.Select(r => r.ToDto()).ToList();
    }

    public async Task<IReadOnlyList<FormatAVoucherBlock>> QueryVouchersForFormatAAsync(
        PurchaseQueryFilter filter,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        (string whereClause, DynamicParameters parameters) = BuildWhereClause(filter);

        string sql = $"""
            SELECT pi.id AS PurchaseItemId,
                   pv.id AS VoucherId,
                   pv.doc_no AS DocNo,
                   pv.doc_date AS DocDate,
                   pv.doc_type AS DocType,
                   s.canonical_name AS SupplierName,
                   pv.invoice_no AS InvoiceNo,
                   pi.warehouse_name AS WarehouseName,
                   pi.material_name AS MaterialName,
                   pi.spec AS Spec,
                   pi.unit AS Unit,
                   pi.quantity_scaled6 AS QuantityScaled6,
                   pi.delivery_weight_scaled6 AS DeliveryWeightScaled6,
                   pi.pricing_mode AS ItemPricingMode,
                   pi.remark AS Remark,
                   pi.ref_doc_no AS RefDocNo,
                   pi.ref_year_month AS RefYearMonth,
                   pi.calc_status AS CalcStatus,
                   pi.reconcile_status AS ReconcileStatus,
                   pi.is_locked AS IsLocked,
                   pc.applied_pricing_mode AS AppliedPricingMode,
                   pc.applied_drawing_weight_scaled6 AS AppliedDrawingWeightScaled6,
                   pc.unit_weight_deviation_scaled6 AS UnitWeightDeviationScaled6,
                   COALESCE(pc.is_overweight_capped, 0) AS IsOverweightCapped,
                   pc.applied_unit_price_scaled6 AS AppliedUnitPriceScaled6,
                   pc.computed_unit_price_exact AS ComputedUnitPriceExact,
                   pc.applied_tax_rate_scaled6 AS AppliedTaxRateScaled6,
                   pc.net_amount_scaled4 AS NetAmountScaled4,
                   pc.tax_amount_scaled4 AS TaxAmountScaled4,
                   pc.gross_amount_scaled4 AS GrossAmountScaled4
            FROM purchase_items pi
            INNER JOIN purchase_vouchers pv ON pv.id = pi.voucher_id
            INNER JOIN suppliers s ON s.id = pv.supplier_id
            LEFT JOIN purchase_calculations pc ON pc.purchase_item_id = pi.id
            {whereClause}
            ORDER BY pv.doc_date ASC, pv.doc_no ASC, pi.line_order ASC;
            """;

        var rows = (await conn.QueryAsync<DetailQueryRow>(
            new CommandDefinition(sql, parameters, cancellationToken: ct))).ToList();

        return rows
            .GroupBy(r => r.VoucherId)
            .Select(g =>
            {
                DetailQueryRow first = g.First();
                var items = g.Select((r, idx) =>
                {
                    decimal? computedUnitPrice = !string.IsNullOrWhiteSpace(r.ComputedUnitPriceExact)
                        && decimal.TryParse(r.ComputedUnitPriceExact, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal parsed)
                        ? parsed
                        : null;

                    return new FormatAItemRow(
                        SourceRowNo: idx + 1,
                        WarehouseName: r.WarehouseName,
                        MaterialName: r.MaterialName,
                        Spec: r.Spec,
                        Unit: r.Unit,
                        Quantity: FinanceMath.FromScaled6(r.QuantityScaled6),
                        TaxInclusiveUnitPrice: computedUnitPrice,
                        NetAmount: FinanceMath.FromScaled4Nullable(r.NetAmountScaled4),
                        TaxRate: FinanceMath.FromScaled6Nullable(r.AppliedTaxRateScaled6),
                        TaxAmount: FinanceMath.FromScaled4Nullable(r.TaxAmountScaled4),
                        GrossAmount: FinanceMath.FromScaled4Nullable(r.GrossAmountScaled4),
                        RefDocNo: r.RefDocNo,
                        DeliveryWeight: FinanceMath.FromScaled6Nullable(r.DeliveryWeightScaled6),
                        DrawingWeight: FinanceMath.FromScaled6Nullable(r.AppliedDrawingWeightScaled6),
                        PricePerKg: FinanceMath.FromScaled6Nullable(r.AppliedUnitPriceScaled6),
                        UnitWeightDeviation: FinanceMath.FromScaled6Nullable(r.UnitWeightDeviationScaled6));
                }).ToList();

                bool hasCalc = items.Any(x => x.GrossAmount.HasValue);
                decimal? declaredGross = hasCalc
                    ? FinanceMath.RoundAmount(items.Sum(x => x.GrossAmount ?? 0m))
                    : null;

                return new FormatAVoucherBlock(
                    DocNo: first.DocNo,
                    DocDate: SqliteEnumMapper.FromDbDate(first.DocDate),
                    DocType: first.DocType,
                    SupplierName: first.SupplierName,
                    InvoiceNo: first.InvoiceNo,
                    DeclaredGrossTotal: declaredGross,
                    Items: items);
            })
            .ToList();
    }

    public async Task<IReadOnlyList<PurchaseCalculationCandidate>> QueryCalculationCandidatesAsync(
        AccountingRunFilter filter,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        var conditions = new List<string>();
        var parameters = new DynamicParameters();

        if (!filter.IncludeAlreadyCalculated)
        {
            conditions.Add("pi.calc_status != 'CALCULATED'");
        }

        if (filter.SupplierId.HasValue)
        {
            conditions.Add("pv.supplier_id = @SupplierId");
            parameters.Add("SupplierId", filter.SupplierId.Value);
        }

        if (filter.DocDateFrom.HasValue)
        {
            conditions.Add("pv.doc_date >= @DocDateFrom");
            parameters.Add("DocDateFrom", SqliteEnumMapper.ToDbDate(filter.DocDateFrom.Value));
        }

        if (filter.DocDateTo.HasValue)
        {
            conditions.Add("pv.doc_date <= @DocDateTo");
            parameters.Add("DocDateTo", SqliteEnumMapper.ToDbDate(filter.DocDateTo.Value));
        }

        if (filter.ImportBatchId.HasValue)
        {
            conditions.Add("pi.import_batch_id = @ImportBatchId");
            parameters.Add("ImportBatchId", filter.ImportBatchId.Value);
        }

        if (!string.IsNullOrWhiteSpace(filter.RefYearMonthFrom))
        {
            conditions.Add("pi.ref_year_month >= @RefYmFrom");
            parameters.Add("RefYmFrom", filter.RefYearMonthFrom.Trim());
        }

        if (!string.IsNullOrWhiteSpace(filter.RefYearMonthTo))
        {
            conditions.Add("pi.ref_year_month <= @RefYmTo");
            parameters.Add("RefYmTo", filter.RefYearMonthTo.Trim());
        }

        string where = conditions.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", conditions);

        string sql = $"""
            SELECT pi.id AS ItemId,
                   pv.id AS VoucherId,
                   pv.supplier_id AS SupplierId,
                   s.canonical_name AS SupplierName,
                   pv.doc_no AS DocNo,
                   pv.doc_date AS DocDate,
                   pi.ref_doc_no AS RefDocNo,
                   pi.material_name AS MaterialName,
                   pi.spec AS Spec,
                   pi.quantity_scaled6 AS QuantityScaled6,
                   pi.delivery_weight_scaled6 AS DeliveryWeightScaled6,
                   pi.pricing_mode AS ItemPricingMode,
                   pi.calc_status AS CalcStatus,
                   pi.is_locked AS IsLocked
            FROM purchase_items pi
            INNER JOIN purchase_vouchers pv ON pv.id = pi.voucher_id
            INNER JOIN suppliers s ON s.id = pv.supplier_id
            {where}
            ORDER BY pi.id ASC;
            """;

        IEnumerable<CalcCandidateRow> rows = await conn.QueryAsync<CalcCandidateRow>(
            new CommandDefinition(sql, parameters, cancellationToken: ct));

        return rows.Select(r => new PurchaseCalculationCandidate(
            r.ItemId,
            r.VoucherId,
            r.SupplierId,
            r.SupplierName,
            r.DocNo,
            SqliteEnumMapper.FromDbDate(r.DocDate),
            r.RefDocNo,
            r.MaterialName,
            r.Spec,
            FinanceMath.FromScaled6(r.QuantityScaled6),
            FinanceMath.FromScaled6Nullable(r.DeliveryWeightScaled6),
            SqliteEnumMapper.ToCalcStatus(r.CalcStatus),
            r.IsLocked != 0,
            string.IsNullOrWhiteSpace(r.ItemPricingMode) ? null : SqliteEnumMapper.ToPricingMode(r.ItemPricingMode))).ToList();
    }

    public async Task<PurchaseCalculationCandidate?> GetCalculationCandidateByIdAsync(
        long itemId,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        CalcCandidateRow? r = await conn.QuerySingleOrDefaultAsync<CalcCandidateRow>(
            new CommandDefinition(
                """
                SELECT pi.id AS ItemId,
                       pv.id AS VoucherId,
                       pv.supplier_id AS SupplierId,
                       s.canonical_name AS SupplierName,
                       pv.doc_no AS DocNo,
                       pv.doc_date AS DocDate,
                       pi.ref_doc_no AS RefDocNo,
                       pi.material_name AS MaterialName,
                       pi.spec AS Spec,
                       pi.quantity_scaled6 AS QuantityScaled6,
                       pi.delivery_weight_scaled6 AS DeliveryWeightScaled6,
                       pi.pricing_mode AS ItemPricingMode,
                       pi.calc_status AS CalcStatus,
                       pi.is_locked AS IsLocked
                FROM purchase_items pi
                INNER JOIN purchase_vouchers pv ON pv.id = pi.voucher_id
                INNER JOIN suppliers s ON s.id = pv.supplier_id
                WHERE pi.id = @ItemId;
                """,
                new { ItemId = itemId },
                cancellationToken: ct));

        return r is null
            ? null
            : new PurchaseCalculationCandidate(
                r.ItemId, r.VoucherId, r.SupplierId, r.SupplierName, r.DocNo,
                SqliteEnumMapper.FromDbDate(r.DocDate), r.RefDocNo, r.MaterialName, r.Spec,
                FinanceMath.FromScaled6(r.QuantityScaled6),
                FinanceMath.FromScaled6Nullable(r.DeliveryWeightScaled6),
                SqliteEnumMapper.ToCalcStatus(r.CalcStatus),
                r.IsLocked != 0,
                string.IsNullOrWhiteSpace(r.ItemPricingMode) ? null : SqliteEnumMapper.ToPricingMode(r.ItemPricingMode));
    }

    public async Task<bool> UpdateItemDeliveryWeightAsync(
        long itemId,
        decimal deliveryWeight,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        int affected = await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE purchase_items
                SET delivery_weight_scaled6 = @Weight,
                    calc_status = 'PENDING',
                    updated_at = @UpdatedAt
                WHERE id = @ItemId AND is_locked = 0;
                """,
                new
                {
                    ItemId = itemId,
                    Weight = FinanceMath.ToScaled6(deliveryWeight),
                    UpdatedAt = SqliteEnumMapper.NowIso()
                },
                cancellationToken: ct));

        return affected > 0;
    }

    public async Task<int> BatchUpdateDeliveryWeightsByKeyAsync(
        IReadOnlyList<(string BusinessKey, decimal DeliveryWeight)> patches,
        CancellationToken ct = default)
    {
        if (patches.Count == 0) return 0;

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE purchase_items
                SET delivery_weight_scaled6 = @weight,
                    calc_status = 'PENDING',
                    updated_at = @now
                WHERE business_key = @key AND is_locked = 0;
                """;
            SqliteParameter pWeight = cmd.Parameters.Add("@weight", SqliteType.Integer);
            SqliteParameter pNow = cmd.Parameters.Add("@now", SqliteType.Text);
            SqliteParameter pKey = cmd.Parameters.Add("@key", SqliteType.Text);

            string now = SqliteEnumMapper.NowIso();
            int updated = 0;
            foreach ((string key, decimal weight) in patches)
            {
                ct.ThrowIfCancellationRequested();
                pWeight.Value = FinanceMath.ToScaled6(weight);
                pNow.Value = now;
                pKey.Value = key;
                updated += await cmd.ExecuteNonQueryAsync(ct);
            }

            if (ownsTx) await tx.CommitAsync(ct);
            return updated;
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

    public async Task<bool> UpdateVoucherInvoiceNoAsync(
        long voucherId,
        string? invoiceNo,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        string? normalized = string.IsNullOrWhiteSpace(invoiceNo) ? null : TextNormalizer.NormalizeDisplay(invoiceNo);
        int affected = await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE purchase_vouchers
                SET invoice_no = @InvoiceNo,
                    updated_at = @UpdatedAt
                WHERE id = @VoucherId;
                """,
                new
                {
                    VoucherId = voucherId,
                    InvoiceNo = normalized,
                    UpdatedAt = SqliteEnumMapper.NowIso()
                },
                cancellationToken: ct));

        return affected > 0;
    }

    public async Task<IReadOnlyList<ReconcileInternalRow>> QueryInternalRowsForReconcileAsync(
        long supplierId,
        DateOnly dateFrom,
        DateOnly dateTo,
        bool filterByRefYearMonth = false,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        string dateFilterSql = filterByRefYearMonth
            ? "AND pi.ref_year_month >= @YmFrom AND pi.ref_year_month <= @YmTo"
            : "AND pv.doc_date >= @DateFrom AND pv.doc_date <= @DateTo";

        IEnumerable<ReconcileSourceRow> rows = await conn.QueryAsync<ReconcileSourceRow>(
            new CommandDefinition(
                $"""
                SELECT pi.id AS PurchaseItemId,
                       pv.doc_no AS DocNo,
                       pv.doc_date AS DocDate,
                       pi.ref_doc_no AS RefDocNo,
                       pi.material_name AS MaterialName,
                       pi.spec AS Spec,
                       pi.business_key AS BusinessKey,
                       pi.quantity_scaled6 AS QuantityScaled6,
                       pi.delivery_weight_scaled6 AS DeliveryWeightScaled6,
                       pc.applied_drawing_weight_scaled6 AS DrawingWeightScaled6,
                       pc.unit_weight_deviation_scaled6 AS UnitWeightDeviationScaled6,
                       pc.computed_unit_price_exact AS ComputedUnitPriceExact,
                       pc.applied_tax_rate_scaled6 AS AppliedTaxRateScaled6,
                       pc.net_amount_scaled4 AS NetAmountScaled4,
                       pc.tax_amount_scaled4 AS TaxAmountScaled4,
                       pc.gross_amount_scaled4 AS GrossAmountScaled4
                FROM purchase_items pi
                INNER JOIN purchase_vouchers pv ON pv.id = pi.voucher_id
                LEFT JOIN purchase_calculations pc ON pc.purchase_item_id = pi.id
                WHERE pv.supplier_id = @SupplierId
                  {dateFilterSql}
                ORDER BY pv.doc_date ASC, pv.doc_no ASC, pi.line_order ASC;
                """,
                new
                {
                    SupplierId = supplierId,
                    DateFrom = SqliteEnumMapper.ToDbDate(dateFrom),
                    DateTo = SqliteEnumMapper.ToDbDate(dateTo),
                    YmFrom = dateFrom.ToString("yyyy-MM"),
                    YmTo = dateTo.ToString("yyyy-MM")
                },
                cancellationToken: ct));

        return rows.Select(r =>
        {
            decimal? unitPrice = !string.IsNullOrWhiteSpace(r.ComputedUnitPriceExact)
                && decimal.TryParse(r.ComputedUnitPriceExact, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal up)
                ? up
                : null;

            return new ReconcileInternalRow(
                PurchaseItemId: r.PurchaseItemId,
                DocNo: r.DocNo,
                DocDate: SqliteEnumMapper.FromDbDate(r.DocDate),
                RefDocNo: r.RefDocNo,
                MaterialName: r.MaterialName,
                Spec: r.Spec,
                BusinessKey: r.BusinessKey,
                Quantity: FinanceMath.FromScaled6(r.QuantityScaled6),
                DeliveryWeight: FinanceMath.FromScaled6Nullable(r.DeliveryWeightScaled6),
                DrawingWeight: FinanceMath.FromScaled6Nullable(r.DrawingWeightScaled6),
                UnitWeightDeviation: FinanceMath.FromScaled6Nullable(r.UnitWeightDeviationScaled6),
                UnitPrice: unitPrice,
                NetAmount: FinanceMath.FromScaled4Nullable(r.NetAmountScaled4),
                TaxAmount: FinanceMath.FromScaled4Nullable(r.TaxAmountScaled4),
                GrossAmount: FinanceMath.FromScaled4Nullable(r.GrossAmountScaled4),
                TaxRate: FinanceMath.FromScaled6Nullable(r.AppliedTaxRateScaled6));
        }).ToList();
    }

    private sealed class ReconcileSourceRow
    {
        public long PurchaseItemId { get; set; }
        public string DocNo { get; set; } = string.Empty;
        public string DocDate { get; set; } = string.Empty;
        public string RefDocNo { get; set; } = string.Empty;
        public string MaterialName { get; set; } = string.Empty;
        public string Spec { get; set; } = string.Empty;
        public string BusinessKey { get; set; } = string.Empty;
        public long QuantityScaled6 { get; set; }
        public long? DeliveryWeightScaled6 { get; set; }
        public long? DrawingWeightScaled6 { get; set; }
        public long? UnitWeightDeviationScaled6 { get; set; }
        public string? ComputedUnitPriceExact { get; set; }
        public long? AppliedTaxRateScaled6 { get; set; }
        public long? NetAmountScaled4 { get; set; }
        public long? TaxAmountScaled4 { get; set; }
        public long? GrossAmountScaled4 { get; set; }
    }

    private sealed class CalcCandidateRow
    {
        public long ItemId { get; set; }
        public long VoucherId { get; set; }
        public long SupplierId { get; set; }
        public string SupplierName { get; set; } = string.Empty;
        public string DocNo { get; set; } = string.Empty;
        public string DocDate { get; set; } = string.Empty;
        public string RefDocNo { get; set; } = string.Empty;
        public string MaterialName { get; set; } = string.Empty;
        public string Spec { get; set; } = string.Empty;
        public long QuantityScaled6 { get; set; }
        public long? DeliveryWeightScaled6 { get; set; }
        public string? ItemPricingMode { get; set; }
        public string CalcStatus { get; set; } = "PENDING";
        public int IsLocked { get; set; }
    }

    public async Task<PurchaseTotalsSummary> QueryTotalsAsync(
        PurchaseQueryFilter filter,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        (string whereClause, DynamicParameters parameters) = BuildWhereClause(filter);

        string sql = $"""
            SELECT COUNT(*) AS RowCount,
                   CAST(COALESCE(SUM(pi.quantity_scaled6), 0) AS INTEGER) AS TotalQtyScaled6,
                   CAST(COALESCE(SUM(pc.net_amount_scaled4), 0) AS INTEGER) AS TotalNetScaled4,
                   CAST(COALESCE(SUM(pc.tax_amount_scaled4), 0) AS INTEGER) AS TotalTaxScaled4,
                   CAST(COALESCE(SUM(pc.gross_amount_scaled4), 0) AS INTEGER) AS TotalGrossScaled4
            FROM purchase_items pi
            INNER JOIN purchase_vouchers pv ON pv.id = pi.voucher_id
            LEFT JOIN purchase_calculations pc ON pc.purchase_item_id = pi.id
            {whereClause};
            """;

        TotalsRow row = await conn.QuerySingleAsync<TotalsRow>(
            new CommandDefinition(sql, parameters, cancellationToken: ct));

        return new PurchaseTotalsSummary(
            row.RowCount,
            FinanceMath.FromScaled6(row.TotalQtyScaled6),
            FinanceMath.FromScaled4(row.TotalNetScaled4),
            FinanceMath.FromScaled4(row.TotalTaxScaled4),
            FinanceMath.FromScaled4(row.TotalGrossScaled4));
    }

    public async Task<bool> CanRevertBatchAsync(long batchId, CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        long lockedCount = await session.Connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                SELECT COUNT(*)
                FROM purchase_items
                WHERE (import_batch_id = @BatchId OR last_updated_batch_id = @BatchId)
                  AND is_locked = 1;
                """,
                new { BatchId = batchId },
                transaction: session.Transaction,
                cancellationToken: ct));

        return lockedCount == 0;
    }

    public async Task<int> RevertBatchItemsAsync(long batchId, CancellationToken ct = default)
    {
        if (!await CanRevertBatchAsync(batchId, ct))
        {
            throw new InvalidOperationException("该批次创建或覆盖的明细中存在已核销锁定记录，禁止撤销整批导入。");
        }

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            string now = SqliteEnumMapper.NowIso();

            // 1. 还原被该批次冲突覆盖过的历史记录，而非误删原批次合法数据 (P0-2)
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
                await conn.ExecuteAsync(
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
                        DELETE FROM purchase_calculations WHERE purchase_item_id = @PurchaseItemId;
                        DELETE FROM purchase_item_revisions WHERE id = @RevisionId;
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
                            rev.PurchaseItemId,
                            rev.RevisionId
                        },
                        transaction: tx,
                        cancellationToken: ct));
            }

            // 2. 仅删除本批次首次新增入库的采购明细
            int deleted = await conn.ExecuteAsync(
                new CommandDefinition(
                    "DELETE FROM purchase_items WHERE import_batch_id = @BatchId;",
                    new { BatchId = batchId },
                    transaction: tx,
                    cancellationToken: ct));

            // 3. 清理已无任何明细行的孤儿单据头
            await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    DELETE FROM purchase_vouchers
                    WHERE id NOT IN (SELECT DISTINCT voucher_id FROM purchase_items);
                    """,
                    transaction: tx,
                    cancellationToken: ct));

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
            if (ownsTx) await tx.RollbackAsync(CancellationToken.None);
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

    public async Task<DashboardSummary> GetDashboardSummaryAsync(
        BackupInfo? latestBackup,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        DashboardRow row = await conn.QuerySingleAsync<DashboardRow>(
            new CommandDefinition(
                """
                SELECT
                    (SELECT COUNT(*) FROM suppliers WHERE is_active = 1) AS SupplierCount,
                    (SELECT COUNT(*) FROM materials) AS MaterialCount,
                    (SELECT COUNT(*) FROM material_price_rules WHERE is_voided = 0) AS ActivePriceRuleCount,
                    (SELECT COUNT(*) FROM purchase_vouchers) AS VoucherCount,
                    (SELECT COUNT(*) FROM purchase_items) AS PurchaseItemCount,
                    (SELECT COUNT(*) FROM purchase_items WHERE calc_status = 'CALCULATED') AS CalculatedItemCount,
                    (SELECT COUNT(*) FROM purchase_items WHERE calc_status != 'CALCULATED') AS PendingOrExceptionItemCount,
                    CAST(COALESCE((SELECT SUM(gross_amount_scaled4) FROM purchase_calculations), 0) AS INTEGER) AS TotalGrossScaled4,
                    CAST(COALESCE((SELECT SUM(net_amount_scaled4) FROM purchase_calculations), 0) AS INTEGER) AS TotalNetScaled4,
                    CAST(COALESCE((SELECT SUM(tax_amount_scaled4) FROM purchase_calculations), 0) AS INTEGER) AS TotalTaxScaled4,
                    (SELECT batch_no FROM import_batches WHERE status = 'ACTIVE' ORDER BY id DESC LIMIT 1) AS LatestBatchNo,
                    (SELECT imported_at FROM import_batches WHERE status = 'ACTIVE' ORDER BY id DESC LIMIT 1) AS LatestBatchTime;
                """,
                cancellationToken: ct));

        return new DashboardSummary(
            SupplierCount: row.SupplierCount,
            MaterialCount: row.MaterialCount,
            ActivePriceRuleCount: row.ActivePriceRuleCount,
            VoucherCount: row.VoucherCount,
            PurchaseItemCount: row.PurchaseItemCount,
            CalculatedItemCount: row.CalculatedItemCount,
            PendingOrExceptionItemCount: row.PendingOrExceptionItemCount,
            TotalGrossAmount: FinanceMath.FromScaled4(row.TotalGrossScaled4),
            TotalNetAmount: FinanceMath.FromScaled4(row.TotalNetScaled4),
            TotalTaxAmount: FinanceMath.FromScaled4(row.TotalTaxScaled4),
            LatestBatchNo: row.LatestBatchNo,
            LatestBatchTime: row.LatestBatchTime,
            LatestBackup: latestBackup);
    }

    public async Task<IReadOnlyList<MaterialSettlementHistoryItem>> QuerySettlementHistoryByMaterialAsync(
        long materialId,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        IEnumerable<MaterialSettlementRow> rows = await conn.QueryAsync<MaterialSettlementRow>(
            new CommandDefinition(
                """
                SELECT pc.purchase_item_id AS PurchaseItemId,
                       pv.supplier_id AS SupplierId,
                       s.canonical_name AS SupplierName,
                       pv.doc_no AS DocNo,
                       pv.doc_date AS DocDate,
                       pi.ref_doc_no AS RefDocNo,
                       pi.ref_year_month AS RefYearMonth,
                       pc.price_rule_id AS PriceRuleId,
                       pc.price_match_source AS PriceMatchSource,
                       pc.applied_pricing_mode AS AppliedPricingMode,
                       pi.quantity_scaled6 AS QuantityScaled6,
                       pi.delivery_weight_scaled6 AS DeliveryWeightScaled6,
                       pc.applied_drawing_weight_scaled6 AS AppliedDrawingWeightScaled6,
                       pc.billable_unit_weight_scaled6 AS BillableUnitWeightScaled6,
                       pc.unit_weight_deviation_scaled6 AS UnitWeightDeviationScaled6,
                       pc.is_overweight_capped AS IsOverweightCapped,
                       pc.applied_unit_price_scaled6 AS AppliedUnitPriceScaled6,
                       pc.computed_unit_price_exact AS ComputedUnitPriceExact,
                       pc.applied_tax_rate_scaled6 AS AppliedTaxRateScaled6,
                       pc.gross_amount_scaled4 AS GrossAmountScaled4,
                       pi.is_locked AS IsLocked
                FROM purchase_calculations pc
                INNER JOIN material_price_rules r ON r.id = pc.price_rule_id
                INNER JOIN purchase_items pi ON pi.id = pc.purchase_item_id
                INNER JOIN purchase_vouchers pv ON pv.id = pi.voucher_id
                INNER JOIN suppliers s ON s.id = pv.supplier_id
                WHERE r.material_id = @MaterialId
                ORDER BY pv.doc_date ASC, pv.doc_no ASC, pi.line_order ASC;
                """,
                new { MaterialId = materialId },
                cancellationToken: ct));

        return rows.Select(r => r.ToDto()).ToList();
    }

    private static (string WhereClause, DynamicParameters Parameters) BuildWhereClause(PurchaseQueryFilter filter)
    {
        var conditions = new List<string>();
        var parameters = new DynamicParameters();

        if (filter.SupplierId.HasValue)
        {
            conditions.Add("pv.supplier_id = @SupplierId");
            parameters.Add("SupplierId", filter.SupplierId.Value);
        }

        if (filter.DocDateFrom.HasValue)
        {
            conditions.Add("pv.doc_date >= @DocDateFrom");
            parameters.Add("DocDateFrom", SqliteEnumMapper.ToDbDate(filter.DocDateFrom.Value));
        }

        if (filter.DocDateTo.HasValue)
        {
            conditions.Add("pv.doc_date <= @DocDateTo");
            parameters.Add("DocDateTo", SqliteEnumMapper.ToDbDate(filter.DocDateTo.Value));
        }

        if (filter.ImportBatchId.HasValue)
        {
            conditions.Add("pi.import_batch_id = @ImportBatchId");
            parameters.Add("ImportBatchId", filter.ImportBatchId.Value);
        }

        if (filter.CalcStatus.HasValue)
        {
            conditions.Add("pi.calc_status = @CalcStatus");
            parameters.Add("CalcStatus", SqliteEnumMapper.ToDb(filter.CalcStatus.Value));
        }

        if (filter.ReconcileStatus.HasValue)
        {
            conditions.Add("pi.reconcile_status = @ReconcileStatus");
            parameters.Add("ReconcileStatus", SqliteEnumMapper.ToDb(filter.ReconcileStatus.Value));
        }

        if (!string.IsNullOrWhiteSpace(filter.RefYearMonthFrom))
        {
            conditions.Add("pi.ref_year_month >= @RefYmFrom");
            parameters.Add("RefYmFrom", filter.RefYearMonthFrom.Trim());
        }

        if (!string.IsNullOrWhiteSpace(filter.RefYearMonthTo))
        {
            conditions.Add("pi.ref_year_month <= @RefYmTo");
            parameters.Add("RefYmTo", filter.RefYearMonthTo.Trim());
        }

        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            string kw = filter.Keyword.Trim();
            if (kw.Length >= 3)
            {
                // P2-9：>= 3 字符关键词通过 FTS5 trigram 倒排索引 + 单据头表 UNION 驱动主键查找，彻底消除 10 万行全表扫描
                string escapedPhrase = "\"" + kw.Replace("\"", "\"\"") + "\"";
                conditions.Add(
                    """
                    pi.id IN (
                        SELECT rowid FROM purchase_items_fts WHERE purchase_items_fts MATCH @FtsKw
                        UNION
                        SELECT pi2.id FROM purchase_items pi2
                        INNER JOIN purchase_vouchers pv2 ON pv2.id = pi2.voucher_id
                        WHERE pv2.doc_no LIKE @Kw
                    )
                    """);
                parameters.Add("Kw", $"%{kw}%");
                parameters.Add("FtsKw", escapedPhrase);
            }
            else
            {
                conditions.Add("(pv.doc_no LIKE @Kw OR pi.ref_doc_no LIKE @Kw OR pi.material_name LIKE @Kw OR pi.spec LIKE @Kw)");
                parameters.Add("Kw", $"%{kw}%");
            }
        }

        string whereClause = conditions.Count == 0
            ? string.Empty
            : "WHERE " + string.Join(" AND ", conditions);

        return (whereClause, parameters);
    }

    private sealed class ExistingSnapshotRow
    {
        public long ItemId { get; set; }
        public string BusinessKey { get; set; } = string.Empty;
        public string ContentFingerprint { get; set; } = string.Empty;
        public int IsLocked { get; set; }
        public string BatchNo { get; set; } = string.Empty;
        public long QuantityScaled6 { get; set; }
        public long? DeliveryWeightScaled6 { get; set; }
    }

    private sealed class DetailQueryRow
    {
        public long PurchaseItemId { get; set; }
        public long VoucherId { get; set; }
        public string DocNo { get; set; } = string.Empty;
        public string DocDate { get; set; } = string.Empty;
        public string? DocType { get; set; }
        public string SupplierName { get; set; } = string.Empty;
        public string? InvoiceNo { get; set; }
        public string? WarehouseName { get; set; }
        public string MaterialName { get; set; } = string.Empty;
        public string Spec { get; set; } = string.Empty;
        public string Unit { get; set; } = string.Empty;
        public long QuantityScaled6 { get; set; }
        public long? DeliveryWeightScaled6 { get; set; }
        public string? ItemPricingMode { get; set; }
        public string? Remark { get; set; }
        public string RefDocNo { get; set; } = string.Empty;
        public string? RefYearMonth { get; set; }
        public string CalcStatus { get; set; } = "PENDING";
        public string ReconcileStatus { get; set; } = "UNRECONCILED";
        public int IsLocked { get; set; }
        public string? AppliedPricingMode { get; set; }
        public long? AppliedDrawingWeightScaled6 { get; set; }
        public long? UnitWeightDeviationScaled6 { get; set; }
        public int IsOverweightCapped { get; set; }
        public long? AppliedUnitPriceScaled6 { get; set; }
        public string? ComputedUnitPriceExact { get; set; }
        public long? AppliedTaxRateScaled6 { get; set; }
        public long? NetAmountScaled4 { get; set; }
        public long? TaxAmountScaled4 { get; set; }
        public long? GrossAmountScaled4 { get; set; }

        public PurchaseDetailView ToDto() => new(
            PurchaseItemId,
            VoucherId,
            DocNo,
            SqliteEnumMapper.FromDbDate(DocDate),
            DocType,
            SupplierName,
            InvoiceNo,
            WarehouseName,
            MaterialName,
            Spec,
            Unit,
            FinanceMath.FromScaled6(QuantityScaled6),
            FinanceMath.FromScaled6Nullable(DeliveryWeightScaled6),
            RefDocNo,
            RefYearMonth,
            SqliteEnumMapper.ToCalcStatus(CalcStatus),
            SqliteEnumMapper.ToReconcileStatus(ReconcileStatus),
            IsLocked != 0,
            FinanceMath.FromScaled6Nullable(AppliedDrawingWeightScaled6),
            FinanceMath.FromScaled6Nullable(UnitWeightDeviationScaled6),
            IsOverweightCapped != 0,
            FinanceMath.FromScaled6Nullable(AppliedUnitPriceScaled6),
            ComputedUnitPriceExact,
            FinanceMath.FromScaled6Nullable(AppliedTaxRateScaled6),
            FinanceMath.FromScaled4Nullable(NetAmountScaled4),
            FinanceMath.FromScaled4Nullable(TaxAmountScaled4),
            FinanceMath.FromScaled4Nullable(GrossAmountScaled4),
            Remark,
            string.IsNullOrWhiteSpace(ItemPricingMode) ? null : SqliteEnumMapper.ToPricingMode(ItemPricingMode),
            string.IsNullOrWhiteSpace(AppliedPricingMode) ? null : SqliteEnumMapper.ToPricingMode(AppliedPricingMode));
    }

    private sealed class TotalsRow
    {
        public long RowCount { get; set; }
        public long TotalQtyScaled6 { get; set; }
        public long TotalNetScaled4 { get; set; }
        public long TotalTaxScaled4 { get; set; }
        public long TotalGrossScaled4 { get; set; }
    }

    private sealed class DashboardRow
    {
        public long SupplierCount { get; set; }
        public long MaterialCount { get; set; }
        public long ActivePriceRuleCount { get; set; }
        public long VoucherCount { get; set; }
        public long PurchaseItemCount { get; set; }
        public long CalculatedItemCount { get; set; }
        public long PendingOrExceptionItemCount { get; set; }
        public long TotalGrossScaled4 { get; set; }
        public long TotalNetScaled4 { get; set; }
        public long TotalTaxScaled4 { get; set; }
        public string? LatestBatchNo { get; set; }
        public string? LatestBatchTime { get; set; }
    }

    private sealed class MaterialSettlementRow
    {
        public long PurchaseItemId { get; set; }
        public long SupplierId { get; set; }
        public string SupplierName { get; set; } = string.Empty;
        public string DocNo { get; set; } = string.Empty;
        public string DocDate { get; set; } = string.Empty;
        public string RefDocNo { get; set; } = string.Empty;
        public string? RefYearMonth { get; set; }
        public long PriceRuleId { get; set; }
        public string PriceMatchSource { get; set; } = "REF_DOC_MONTH";
        public string AppliedPricingMode { get; set; } = "WEIGHT_CAPPED_KG";
        public long QuantityScaled6 { get; set; }
        public long? DeliveryWeightScaled6 { get; set; }
        public long AppliedDrawingWeightScaled6 { get; set; }
        public long BillableUnitWeightScaled6 { get; set; }
        public long? UnitWeightDeviationScaled6 { get; set; }
        public int IsOverweightCapped { get; set; }
        public long AppliedUnitPriceScaled6 { get; set; }
        public string ComputedUnitPriceExact { get; set; } = string.Empty;
        public long AppliedTaxRateScaled6 { get; set; }
        public long GrossAmountScaled4 { get; set; }
        public int IsLocked { get; set; }

        public MaterialSettlementHistoryItem ToDto()
        {
            PricingMode mode = SqliteEnumMapper.ToPricingMode(AppliedPricingMode);
            decimal billableWeight = FinanceMath.FromScaled6(BillableUnitWeightScaled6);
            decimal appliedUnitPrice = FinanceMath.FromScaled6(AppliedUnitPriceScaled6);
            decimal computedUnitPrice = decimal.TryParse(
                ComputedUnitPriceExact,
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out decimal parsed)
                ? parsed
                : (mode == PricingMode.WeightCappedKg
                    ? FinanceMath.RoundMetric(billableWeight * appliedUnitPrice)
                    : FinanceMath.RoundMetric(appliedUnitPrice));

            string exactText = string.IsNullOrWhiteSpace(ComputedUnitPriceExact)
                ? FinanceMath.FormatMetric(computedUnitPrice)
                : ComputedUnitPriceExact;

            return new MaterialSettlementHistoryItem(
                PurchaseItemId: PurchaseItemId,
                SupplierId: SupplierId,
                SupplierName: SupplierName,
                DocNo: DocNo,
                DocDate: SqliteEnumMapper.FromDbDate(DocDate),
                RefDocNo: RefDocNo,
                RefYearMonth: RefYearMonth,
                PriceRuleId: PriceRuleId,
                PriceMatchSource: SqliteEnumMapper.ToPriceMatchSource(PriceMatchSource),
                AppliedPricingMode: mode,
                Quantity: FinanceMath.FromScaled6(QuantityScaled6),
                DeliveryWeight: FinanceMath.FromScaled6Nullable(DeliveryWeightScaled6),
                AppliedDrawingWeight: FinanceMath.FromScaled6(AppliedDrawingWeightScaled6),
                BillableUnitWeight: billableWeight,
                UnitWeightDeviation: FinanceMath.FromScaled6Nullable(UnitWeightDeviationScaled6),
                IsOverweightCapped: IsOverweightCapped != 0,
                AppliedUnitPrice: appliedUnitPrice,
                ComputedUnitPrice: computedUnitPrice,
                ComputedUnitPriceExact: exactText,
                AppliedTaxRate: FinanceMath.FromScaled6(AppliedTaxRateScaled6),
                GrossAmount: FinanceMath.FromScaled4(GrossAmountScaled4),
                IsLocked: IsLocked != 0);
        }
    }
}
