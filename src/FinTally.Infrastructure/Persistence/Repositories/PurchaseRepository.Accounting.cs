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
    public async Task<int> SaveCalculationsBatchAsync(
        IReadOnlyList<(long ItemId, CalcStatus Status, PurchaseCalculation? Calculation)> updates,
        CancellationToken ct = default)
    {
        if (updates.Count == 0)
        {
            return 0;
        }

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? conn.BeginTransaction(deferred: false);
        try
        {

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

        if (ownsTx) await tx.CommitAsync(ct);
        return updated;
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
            conditions.Add("(pi.import_batch_id = @ImportBatchId OR pi.last_updated_batch_id = @ImportBatchId)");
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
                   pi.is_locked AS IsLocked,
                   pc.price_match_source AS CurrentMatchSource
            FROM purchase_items pi
            INNER JOIN purchase_vouchers pv ON pv.id = pi.voucher_id
            INNER JOIN suppliers s ON s.id = pv.supplier_id
            LEFT JOIN purchase_calculations pc ON pc.purchase_item_id = pi.id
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
            string.IsNullOrWhiteSpace(r.ItemPricingMode) ? null : SqliteEnumMapper.ToPricingMode(r.ItemPricingMode),
            string.IsNullOrWhiteSpace(r.CurrentMatchSource) ? null : SqliteEnumMapper.ToPriceMatchSource(r.CurrentMatchSource))).ToList();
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
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? conn.BeginTransaction(deferred: false);
        try
        {
            long newWeightScaled6 = FinanceMath.ToScaled6(deliveryWeight);
            var meta = await conn.QuerySingleOrDefaultAsync<(string DocDate, string SupplierName, string? WarehouseName, string MaterialName, string Spec, string Unit, long QuantityScaled6, string RefDocNo, string? Remark)>(
                new CommandDefinition(
                    """
                    SELECT pv.doc_date, s.canonical_name, pi.warehouse_name, pi.material_name, pi.spec,
                           pi.unit, pi.quantity_scaled6, pi.ref_doc_no, pi.remark
                    FROM purchase_items pi
                    INNER JOIN purchase_vouchers pv ON pv.id = pi.voucher_id
                    INNER JOIN suppliers s ON s.id = pv.supplier_id
                    WHERE pi.id = @ItemId AND pi.is_locked = 0;
                    """,
                    new { ItemId = itemId },
                    transaction: tx,
                    cancellationToken: ct));

            if (string.IsNullOrEmpty(meta.DocDate))
            {
                if (ownsTx) await tx.CommitAsync(ct);
                return false;
            }

            string newFp = TextNormalizer.BuildPurchaseContentFingerprint(
                meta.DocDate, meta.SupplierName, meta.WarehouseName, meta.MaterialName, meta.Spec,
                meta.Unit, meta.QuantityScaled6, newWeightScaled6, meta.RefDocNo, meta.Remark);

            int affected = await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    UPDATE purchase_items
                    SET delivery_weight_scaled6 = @Weight,
                        content_fingerprint = @Fingerprint,
                        calc_status = 'PENDING',
                        updated_at = @UpdatedAt
                    WHERE id = @ItemId AND is_locked = 0;
                    """,
                    new
                    {
                        ItemId = itemId,
                        Weight = newWeightScaled6,
                        Fingerprint = newFp,
                        UpdatedAt = SqliteEnumMapper.NowIso()
                    },
                    transaction: tx,
                    cancellationToken: ct));

            if (affected > 0)
            {
                await conn.ExecuteAsync(
                    new CommandDefinition(
                        "DELETE FROM purchase_calculations WHERE purchase_item_id = @ItemId;",
                        new { ItemId = itemId },
                        transaction: tx,
                        cancellationToken: ct));
            }

            if (ownsTx) await tx.CommitAsync(ct);
            return affected > 0;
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

    public async Task<int> BatchUpdateDeliveryWeightsByKeyAsync(
        IReadOnlyList<(string BusinessKey, decimal DeliveryWeight)> patches,
        CancellationToken ct = default)
    {
        if (patches.Count == 0) return 0;

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? conn.BeginTransaction(deferred: false);
        try
        {
            string now = SqliteEnumMapper.NowIso();
            int updated = 0;

            await using SqliteCommand selCmd = conn.CreateCommand();
            selCmd.Transaction = tx;
            selCmd.CommandText = """
                SELECT pi.id, pv.doc_date, s.canonical_name, pi.warehouse_name, pi.material_name, pi.spec,
                       pi.unit, pi.quantity_scaled6, pi.ref_doc_no, pi.remark
                FROM purchase_items pi
                INNER JOIN purchase_vouchers pv ON pv.id = pi.voucher_id
                INNER JOIN suppliers s ON s.id = pv.supplier_id
                WHERE pi.business_key = @key AND pi.is_locked = 0;
                """;
            SqliteParameter sKey = selCmd.Parameters.Add("@key", SqliteType.Text);

            await using SqliteCommand updCmd = conn.CreateCommand();
            updCmd.Transaction = tx;
            updCmd.CommandText = """
                UPDATE purchase_items
                SET delivery_weight_scaled6 = @weight,
                    content_fingerprint = @fp,
                    calc_status = 'PENDING',
                    updated_at = @now
                WHERE id = @id AND is_locked = 0;
                """;
            SqliteParameter pWeight = updCmd.Parameters.Add("@weight", SqliteType.Integer);
            SqliteParameter pFp = updCmd.Parameters.Add("@fp", SqliteType.Text);
            SqliteParameter pNow = updCmd.Parameters.Add("@now", SqliteType.Text);
            SqliteParameter pId = updCmd.Parameters.Add("@id", SqliteType.Integer);

            await using SqliteCommand delCalcCmd = conn.CreateCommand();
            delCalcCmd.Transaction = tx;
            delCalcCmd.CommandText = "DELETE FROM purchase_calculations WHERE purchase_item_id = @id;";
            SqliteParameter dId = delCalcCmd.Parameters.Add("@id", SqliteType.Integer);

            foreach ((string key, decimal weight) in patches)
            {
                ct.ThrowIfCancellationRequested();
                sKey.Value = key;
                await using SqliteDataReader reader = await selCmd.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                {
                    continue;
                }

                long itemId = reader.GetInt64(0);
                string docDate = reader.GetString(1);
                string supplierName = reader.GetString(2);
                string? wh = reader.IsDBNull(3) ? null : reader.GetString(3);
                string matName = reader.GetString(4);
                string spec = reader.GetString(5);
                string unit = reader.GetString(6);
                long qtyScaled6 = reader.GetInt64(7);
                string refDocNo = reader.GetString(8);
                string? remark = reader.IsDBNull(9) ? null : reader.GetString(9);
                await reader.CloseAsync();

                long wScaled6 = FinanceMath.ToScaled6(weight);
                pWeight.Value = wScaled6;
                pFp.Value = TextNormalizer.BuildPurchaseContentFingerprint(
                    docDate, supplierName, wh, matName, spec, unit, qtyScaled6, wScaled6, refDocNo, remark);
                pNow.Value = now;
                pId.Value = itemId;
                int rows = await updCmd.ExecuteNonQueryAsync(ct);
                if (rows > 0)
                {
                    dId.Value = itemId;
                    await delCalcCmd.ExecuteNonQueryAsync(ct);
                    updated += rows;
                }
            }

            if (ownsTx) await tx.CommitAsync(ct);
            return updated;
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

    public async Task<bool> UpdateVoucherInvoiceNoAsync(
        long voucherId,
        string? invoiceNo,
        CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        long lockedCount = await session.Connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT COUNT(*) FROM purchase_items WHERE voucher_id = @VoucherId AND is_locked = 1;",
                new { VoucherId = voucherId },
                transaction: session.Transaction,
                cancellationToken: ct));

        if (lockedCount > 0)
        {
            throw new InvalidOperationException($"该单据下存在 {lockedCount} 条已核销锁定的明细行，禁止直接修改发票号，请先反核销解锁。");
        }

        string? normalized = string.IsNullOrWhiteSpace(invoiceNo) ? null : TextNormalizer.NormalizeDisplay(invoiceNo);
        int affected = await session.Connection.ExecuteAsync(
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
                transaction: session.Transaction,
                cancellationToken: ct));

        return affected > 0;
    }

}
