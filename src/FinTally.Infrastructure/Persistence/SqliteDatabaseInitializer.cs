using System.Globalization;
using Dapper;
using FinTally.Application.Abstractions;
using FinTally.Domain.Engines;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;
using Microsoft.Data.Sqlite;

namespace FinTally.Infrastructure.Persistence;

/// <summary>
/// 基于 SQLite PRAGMA user_version 的幂等数据库版本迁移器。
/// </summary>
public sealed class SqliteDatabaseInitializer : IDatabaseInitializer
{
    public const int CurrentSchemaVersion = 6;
    private readonly ISqliteConnectionFactory _connectionFactory;

    public SqliteDatabaseInitializer(ISqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        await conn.ExecuteAsync("PRAGMA journal_mode = WAL;");
        await conn.ExecuteAsync("PRAGMA journal_size_limit = 67108864;");

        int fastVersion = await conn.ExecuteScalarAsync<int>("PRAGMA user_version;");
        if (fastVersion >= CurrentSchemaVersion)
        {
            return;
        }

        // SQLite 重建含外键被引用的主表（v6）前，必须在事务外关闭 foreign_keys 检查
        await conn.ExecuteAsync("PRAGMA foreign_keys = OFF;");
        try
        {
            await using var tx = conn.BeginTransaction(deferred: false); // BEGIN IMMEDIATE 防止双启动并发迁移竞态
            int currentVersion = await conn.ExecuteScalarAsync<int>("PRAGMA user_version;", transaction: tx);

            if (currentVersion >= CurrentSchemaVersion)
            {
                await tx.CommitAsync(ct);
                return;
            }

            if (currentVersion < 1)
            {
                await conn.ExecuteAsync(InitialSchemaSql, transaction: tx);
                string now = SqliteEnumMapper.NowIso();
                await conn.ExecuteAsync(
                    """
                    INSERT OR IGNORE INTO app_settings (setting_key, setting_value, updated_at) VALUES
                        ('tolerance_amount_scaled4', '0', @Now),
                        ('auto_backup_before_import', 'true', @Now),
                        ('max_backup_retention', '30', @Now),
                        ('tray_minimize_on_close', 'true', @Now),
                        ('tray_minimize_on_minimize', 'false', @Now),
                        ('auto_open_exported_file', 'true', @Now);
                    """,
                    new { Now = now },
                    tx);
                await conn.ExecuteAsync("PRAGMA user_version = 1;", transaction: tx);
            }

            if (currentVersion < 2)
            {
                await conn.ExecuteAsync(MigrationV2Sql, transaction: tx);
                await conn.ExecuteAsync("PRAGMA user_version = 2;", transaction: tx);
            }

            if (currentVersion < 3)
            {
                await conn.ExecuteAsync(MigrationV3Sql, transaction: tx);
                await conn.ExecuteAsync("PRAGMA user_version = 3;", transaction: tx);
            }

            if (currentVersion < 4)
            {
                await conn.ExecuteAsync(MigrationV4Sql, transaction: tx);
                await conn.ExecuteAsync("PRAGMA user_version = 4;", transaction: tx);
            }

            if (currentVersion < 5)
            {
                await MigrateToV5TwoDecimalPrecisionAsync(conn, tx, ct);
                await conn.ExecuteAsync("PRAGMA user_version = 5;", transaction: tx);
            }

            if (currentVersion < 6)
            {
                await conn.ExecuteAsync(MigrationV6Sql, transaction: tx);
                await conn.ExecuteAsync("PRAGMA user_version = 6;", transaction: tx);
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            await conn.ExecuteAsync("PRAGMA foreign_keys = ON;");
        }
    }

    /// <summary>
    /// Schema v5 迁移：将数据库已有全部数据中超过 2 位小数的金额与度量字段一律按四舍五入（AwayFromZero）归整至 2 位小数，
    /// 覆盖采购明细（含已核销锁定记录）、冲突覆盖历史快照、物料价格规则、核算快照（重算保持价税守恒）、
    /// 历史对账明细/会话汇总及系统容差配置；税率保持 6 位小数比例精度以防 1.5% 等小数税率失真。
    /// 数据库表结构继续保留 _scaled4 / _scaled6 定点整型列以无缝兼容历史账套与备份恢复。
    /// </summary>
    private static async Task MigrateToV5TwoDecimalPrecisionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken ct)
    {
        // 1. 归整全部采购明细的数量与送货重量（含已锁定记录，并同步刷新内容指纹避免重导误报冲突）
        List<V5PurchaseItemRow> itemsToRound = (await conn.QueryAsync<V5PurchaseItemRow>(
            new CommandDefinition(
                """
                SELECT pi.id AS Id,
                       pv.doc_date AS DocDate,
                       s.canonical_name AS SupplierName,
                       pi.warehouse_name AS WarehouseName,
                       pi.material_name AS MaterialName,
                       pi.spec AS Spec,
                       pi.unit AS Unit,
                       pi.quantity_scaled6 AS QuantityScaled6,
                       pi.delivery_weight_scaled6 AS DeliveryWeightScaled6,
                       pi.ref_doc_no AS RefDocNo,
                       pi.remark AS Remark
                FROM purchase_items pi
                INNER JOIN purchase_vouchers pv ON pv.id = pi.voucher_id
                INNER JOIN suppliers s ON s.id = pv.supplier_id
                WHERE pi.quantity_scaled6 % 10000 != 0
                   OR (pi.delivery_weight_scaled6 IS NOT NULL AND pi.delivery_weight_scaled6 % 10000 != 0);
                """,
                transaction: tx,
                cancellationToken: ct))).ToList();

        if (itemsToRound.Count > 0)
        {
            await using SqliteCommand updateItemCmd = conn.CreateCommand();
            updateItemCmd.Transaction = tx;
            updateItemCmd.CommandText = """
                UPDATE purchase_items
                SET quantity_scaled6 = @qty,
                    delivery_weight_scaled6 = @delW,
                    content_fingerprint = @fp
                WHERE id = @id;
                """;
            SqliteParameter pQty = updateItemCmd.Parameters.Add("@qty", SqliteType.Integer);
            SqliteParameter pDelW = updateItemCmd.Parameters.Add("@delW", SqliteType.Integer);
            SqliteParameter pFp = updateItemCmd.Parameters.Add("@fp", SqliteType.Text);
            SqliteParameter pId = updateItemCmd.Parameters.Add("@id", SqliteType.Integer);

            foreach (V5PurchaseItemRow item in itemsToRound)
            {
                ct.ThrowIfCancellationRequested();
                decimal rawQty = FinanceMath.FromScaled6(item.QuantityScaled6);
                decimal roundedQty = FinanceMath.RoundMetric(rawQty);
                if (rawQty != 0m && roundedQty == 0m)
                {
                    roundedQty = rawQty > 0m ? 0.01m : -0.01m;
                }

                long newQty = FinanceMath.ToScaled6(roundedQty);
                long? newDelW = item.DeliveryWeightScaled6.HasValue
                    ? FinanceMath.ToScaled6(FinanceMath.FromScaled6(item.DeliveryWeightScaled6.Value))
                    : null;
                string newFp = TextNormalizer.BuildPurchaseContentFingerprint(
                    item.DocDate,
                    item.SupplierName,
                    item.WarehouseName,
                    item.MaterialName,
                    item.Spec,
                    item.Unit,
                    newQty,
                    newDelW,
                    item.RefDocNo,
                    item.Remark);

                pQty.Value = newQty;
                pDelW.Value = newDelW.HasValue ? newDelW.Value : DBNull.Value;
                pFp.Value = newFp;
                pId.Value = item.Id;
                await updateItemCmd.ExecuteNonQueryAsync(ct);
            }
        }

        // 2. 归整全部冲突覆盖历史快照（确保撤销历史批次还原时同样保持 2 位小数与指纹一致）
        List<V5RevisionRow> revisionsToRound = (await conn.QueryAsync<V5RevisionRow>(
            new CommandDefinition(
                """
                SELECT r.id AS Id,
                       pv.doc_date AS DocDate,
                       s.canonical_name AS SupplierName,
                       r.prev_warehouse_name AS PrevWarehouseName,
                       pi.material_name AS MaterialName,
                       pi.spec AS Spec,
                       r.prev_unit AS PrevUnit,
                       r.prev_quantity_scaled6 AS PrevQuantityScaled6,
                       r.prev_delivery_weight_scaled6 AS PrevDeliveryWeightScaled6,
                       pi.ref_doc_no AS RefDocNo,
                       r.prev_remark AS PrevRemark
                FROM purchase_item_revisions r
                INNER JOIN purchase_items pi ON pi.id = r.purchase_item_id
                INNER JOIN purchase_vouchers pv ON pv.id = pi.voucher_id
                INNER JOIN suppliers s ON s.id = pv.supplier_id
                WHERE r.prev_quantity_scaled6 % 10000 != 0
                   OR (r.prev_delivery_weight_scaled6 IS NOT NULL AND r.prev_delivery_weight_scaled6 % 10000 != 0);
                """,
                transaction: tx,
                cancellationToken: ct))).ToList();

        if (revisionsToRound.Count > 0)
        {
            await using SqliteCommand updateRevCmd = conn.CreateCommand();
            updateRevCmd.Transaction = tx;
            updateRevCmd.CommandText = """
                UPDATE purchase_item_revisions
                SET prev_quantity_scaled6 = @qty,
                    prev_delivery_weight_scaled6 = @delW,
                    prev_content_fingerprint = @fp
                WHERE id = @id;
                """;
            SqliteParameter pQty = updateRevCmd.Parameters.Add("@qty", SqliteType.Integer);
            SqliteParameter pDelW = updateRevCmd.Parameters.Add("@delW", SqliteType.Integer);
            SqliteParameter pFp = updateRevCmd.Parameters.Add("@fp", SqliteType.Text);
            SqliteParameter pId = updateRevCmd.Parameters.Add("@id", SqliteType.Integer);

            foreach (V5RevisionRow rev in revisionsToRound)
            {
                ct.ThrowIfCancellationRequested();
                decimal rawPrevQty = FinanceMath.FromScaled6(rev.PrevQuantityScaled6);
                decimal roundedPrevQty = FinanceMath.RoundMetric(rawPrevQty);
                if (rawPrevQty != 0m && roundedPrevQty == 0m)
                {
                    roundedPrevQty = rawPrevQty > 0m ? 0.01m : -0.01m;
                }

                long newPrevQty = FinanceMath.ToScaled6(roundedPrevQty);
                long? newPrevDelW = rev.PrevDeliveryWeightScaled6.HasValue
                    ? FinanceMath.ToScaled6(FinanceMath.FromScaled6(rev.PrevDeliveryWeightScaled6.Value))
                    : null;
                string newPrevFp = TextNormalizer.BuildPurchaseContentFingerprint(
                    rev.DocDate,
                    rev.SupplierName,
                    rev.PrevWarehouseName,
                    rev.MaterialName,
                    rev.Spec,
                    rev.PrevUnit,
                    newPrevQty,
                    newPrevDelW,
                    rev.RefDocNo,
                    rev.PrevRemark);

                pQty.Value = newPrevQty;
                pDelW.Value = newPrevDelW.HasValue ? newPrevDelW.Value : DBNull.Value;
                pFp.Value = newPrevFp;
                pId.Value = rev.Id;
                await updateRevCmd.ExecuteNonQueryAsync(ct);
            }
        }

        // 3. 归整全部物料价格规则的图纸重量与批准单价（税率保持 6 位比例精度）
        List<V5PriceRuleRow> rulesToRound = (await conn.QueryAsync<V5PriceRuleRow>(
            new CommandDefinition(
                """
                SELECT r.id AS Id,
                       r.pricing_mode AS PricingMode,
                       r.drawing_weight_scaled6 AS DrawingWeightScaled6,
                       r.unit_price_scaled6 AS UnitPriceScaled6
                FROM material_price_rules r
                WHERE r.drawing_weight_scaled6 % 10000 != 0
                   OR (r.unit_price_scaled6 IS NOT NULL AND r.unit_price_scaled6 % 10000 != 0);
                """,
                transaction: tx,
                cancellationToken: ct))).ToList();

        if (rulesToRound.Count > 0)
        {
            await using SqliteCommand updateRuleCmd = conn.CreateCommand();
            updateRuleCmd.Transaction = tx;
            updateRuleCmd.CommandText = """
                UPDATE material_price_rules
                SET drawing_weight_scaled6 = @drawW,
                    unit_price_scaled6 = @price
                WHERE id = @id;
                """;
            SqliteParameter pDrawW = updateRuleCmd.Parameters.Add("@drawW", SqliteType.Integer);
            SqliteParameter pPrice = updateRuleCmd.Parameters.Add("@price", SqliteType.Integer);
            SqliteParameter pId = updateRuleCmd.Parameters.Add("@id", SqliteType.Integer);

            foreach (V5PriceRuleRow rule in rulesToRound)
            {
                ct.ThrowIfCancellationRequested();
                decimal roundedDrawW = FinanceMath.RoundMetric(FinanceMath.FromScaled6(rule.DrawingWeightScaled6));
                if (string.Equals(rule.PricingMode, "WEIGHT_CAPPED_KG", StringComparison.OrdinalIgnoreCase)
                    && rule.DrawingWeightScaled6 > 0
                    && roundedDrawW <= 0m)
                {
                    roundedDrawW = 0.01m;
                }

                long newDrawW = FinanceMath.ToScaled6(roundedDrawW);
                long? newPrice = rule.UnitPriceScaled6.HasValue
                    ? FinanceMath.ToScaled6(FinanceMath.FromScaled6(rule.UnitPriceScaled6.Value))
                    : null;

                pDrawW.Value = newDrawW;
                pPrice.Value = newPrice.HasValue ? newPrice.Value : DBNull.Value;
                pId.Value = rule.Id;
                await updateRuleCmd.ExecuteNonQueryAsync(ct);
            }
        }

        // 4. 重算归整全部采购明细的核算快照（含已核销锁定记录，保证 2 位四舍五入及 金额 + 税额 ≡ 价税合计）
        List<V5CalcRow> allCalcs = (await conn.QueryAsync<V5CalcRow>(
            new CommandDefinition(
                """
                SELECT pc.purchase_item_id AS PurchaseItemId,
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
                       pc.net_amount_scaled4 AS NetAmountScaled4,
                       pc.tax_amount_scaled4 AS TaxAmountScaled4,
                       pc.gross_amount_scaled4 AS GrossAmountScaled4
                FROM purchase_calculations pc
                INNER JOIN purchase_items pi ON pi.id = pc.purchase_item_id;
                """,
                transaction: tx,
                cancellationToken: ct))).ToList();

        if (allCalcs.Count > 0)
        {
            await using SqliteCommand updateCalcCmd = conn.CreateCommand();
            updateCalcCmd.Transaction = tx;
            updateCalcCmd.CommandText = """
                UPDATE purchase_calculations
                SET applied_drawing_weight_scaled6 = @drawW,
                    billable_unit_weight_scaled6 = @billW,
                    unit_weight_deviation_scaled6 = @devW,
                    is_overweight_capped = @capped,
                    applied_unit_price_scaled6 = @unitPrice,
                    computed_unit_price_exact = @exactPrice,
                    net_amount_scaled4 = @net,
                    tax_amount_scaled4 = @tax,
                    gross_amount_scaled4 = @gross
                WHERE purchase_item_id = @itemId;
                """;

            SqliteParameter pDrawW = updateCalcCmd.Parameters.Add("@drawW", SqliteType.Integer);
            SqliteParameter pBillW = updateCalcCmd.Parameters.Add("@billW", SqliteType.Integer);
            SqliteParameter pDevW = updateCalcCmd.Parameters.Add("@devW", SqliteType.Integer);
            SqliteParameter pCapped = updateCalcCmd.Parameters.Add("@capped", SqliteType.Integer);
            SqliteParameter pUnitPrice = updateCalcCmd.Parameters.Add("@unitPrice", SqliteType.Integer);
            SqliteParameter pExactPrice = updateCalcCmd.Parameters.Add("@exactPrice", SqliteType.Text);
            SqliteParameter pNet = updateCalcCmd.Parameters.Add("@net", SqliteType.Integer);
            SqliteParameter pTax = updateCalcCmd.Parameters.Add("@tax", SqliteType.Integer);
            SqliteParameter pGross = updateCalcCmd.Parameters.Add("@gross", SqliteType.Integer);
            SqliteParameter pItemId = updateCalcCmd.Parameters.Add("@itemId", SqliteType.Integer);

            foreach (V5CalcRow row in allCalcs)
            {
                ct.ThrowIfCancellationRequested();

                PricingMode mode = SqliteEnumMapper.ToPricingMode(row.AppliedPricingMode);
                decimal quantity = FinanceMath.RoundMetric(FinanceMath.FromScaled6(row.QuantityScaled6));
                decimal drawingWeight = FinanceMath.RoundMetric(FinanceMath.FromScaled6(row.AppliedDrawingWeightScaled6));
                decimal unitPrice = FinanceMath.RoundMetric(FinanceMath.FromScaled6(row.AppliedUnitPriceScaled6));
                decimal taxRate = FinanceMath.RoundTaxRate(FinanceMath.FromScaled6(row.AppliedTaxRateScaled6));
                decimal? deliveryWeight = row.DeliveryWeightScaled6.HasValue
                    ? FinanceMath.RoundMetric(FinanceMath.FromScaled6(row.DeliveryWeightScaled6.Value))
                    : (mode == PricingMode.WeightCappedKg
                        ? FinanceMath.RoundMetric(FinanceMath.FromScaled6(row.BillableUnitWeightScaled6))
                        : null);

                long newDrawW;
                long newBillW;
                long? newDevW;
                int newCapped;
                long newUnitPrice;
                string newExactPrice;
                long newNet;
                long newTax;
                long newGross;

                if (mode == PricingMode.WeightCappedKg && (drawingWeight <= 0m || !deliveryWeight.HasValue || deliveryWeight.Value < 0m))
                {
                    // 防御性兜底：异常历史数据无法进入公斤封顶公式时直接做 2 位精度归整与价税守恒
                    decimal fallbackUnitPrice = decimal.TryParse(
                        row.ComputedUnitPriceExact,
                        NumberStyles.Number,
                        CultureInfo.InvariantCulture,
                        out decimal parsedUnit)
                        ? FinanceMath.RoundMetric(parsedUnit)
                        : unitPrice;
                    decimal gross = FinanceMath.RoundAmount(FinanceMath.FromScaled4(row.GrossAmountScaled4));
                    decimal net = taxRate == 0m ? gross : FinanceMath.RoundAmount(gross / (1m + taxRate));
                    decimal tax = gross - net;

                    newDrawW = FinanceMath.ToScaled6(Math.Max(0m, drawingWeight));
                    newBillW = FinanceMath.ToScaled6(Math.Max(0m, FinanceMath.FromScaled6(row.BillableUnitWeightScaled6)));
                    newDevW = row.UnitWeightDeviationScaled6.HasValue
                        ? FinanceMath.ToScaled6(FinanceMath.FromScaled6(row.UnitWeightDeviationScaled6.Value))
                        : null;
                    newCapped = row.IsOverweightCapped;
                    newUnitPrice = FinanceMath.ToScaled6(Math.Max(0m, unitPrice));
                    newExactPrice = FinanceMath.FormatMetric(fallbackUnitPrice);
                    newNet = FinanceMath.ToScaled4(net);
                    newTax = FinanceMath.ToScaled4(tax);
                    newGross = FinanceMath.ToScaled4(gross);
                }
                else
                {
                    PricingCalculationResult calc = PricingCalculator.Calculate(new PricingCalculationInput(
                        PricingMode: mode,
                        Quantity: quantity,
                        DeliveryWeight: deliveryWeight,
                        DrawingWeight: drawingWeight,
                        UnitPrice: Math.Max(0m, unitPrice),
                        TaxRate: Math.Max(0m, taxRate)));

                    newDrawW = FinanceMath.ToScaled6(calc.AppliedDrawingWeight);
                    newBillW = FinanceMath.ToScaled6(calc.BillableUnitWeight);
                    newDevW = calc.UnitWeightDeviation.HasValue
                        ? FinanceMath.ToScaled6(calc.UnitWeightDeviation.Value)
                        : null;
                    newCapped = calc.IsOverweightCapped ? 1 : 0;
                    newUnitPrice = FinanceMath.ToScaled6(calc.AppliedUnitPrice);
                    newExactPrice = calc.ComputedUnitPriceExact;
                    newNet = FinanceMath.ToScaled4(calc.NetAmount);
                    newTax = FinanceMath.ToScaled4(calc.TaxAmount);
                    newGross = FinanceMath.ToScaled4(calc.GrossAmount);
                }

                bool changed = newDrawW != row.AppliedDrawingWeightScaled6
                    || newBillW != row.BillableUnitWeightScaled6
                    || newDevW != row.UnitWeightDeviationScaled6
                    || newCapped != row.IsOverweightCapped
                    || newUnitPrice != row.AppliedUnitPriceScaled6
                    || !string.Equals(newExactPrice, row.ComputedUnitPriceExact, StringComparison.Ordinal)
                    || newNet != row.NetAmountScaled4
                    || newTax != row.TaxAmountScaled4
                    || newGross != row.GrossAmountScaled4;

                if (!changed)
                {
                    continue;
                }

                pDrawW.Value = newDrawW;
                pBillW.Value = newBillW;
                pDevW.Value = newDevW.HasValue ? newDevW.Value : DBNull.Value;
                pCapped.Value = newCapped;
                pUnitPrice.Value = newUnitPrice;
                pExactPrice.Value = newExactPrice;
                pNet.Value = newNet;
                pTax.Value = newTax;
                pGross.Value = newGross;
                pItemId.Value = row.PurchaseItemId;
                await updateCalcCmd.ExecuteNonQueryAsync(ct);
            }
        }

        // 5. 归整全部历史对账明细行中的数量、重量与金额字段至 2 位小数
        List<V5ReconItemRow> reconItemsToRound = (await conn.QueryAsync<V5ReconItemRow>(
            new CommandDefinition(
                """
                SELECT id AS Id,
                       internal_qty_scaled6 AS InternalQtyScaled6,
                       supplier_qty_scaled6 AS SupplierQtyScaled6,
                       internal_weight_scaled6 AS InternalWeightScaled6,
                       supplier_weight_scaled6 AS SupplierWeightScaled6,
                       internal_gross_scaled4 AS InternalGrossScaled4,
                       supplier_gross_scaled4 AS SupplierGrossScaled4,
                       diff_gross_scaled4 AS DiffGrossScaled4
                FROM reconciliation_items
                WHERE (internal_qty_scaled6 IS NOT NULL AND internal_qty_scaled6 % 10000 != 0)
                   OR (supplier_qty_scaled6 IS NOT NULL AND supplier_qty_scaled6 % 10000 != 0)
                   OR (internal_weight_scaled6 IS NOT NULL AND internal_weight_scaled6 % 10000 != 0)
                   OR (supplier_weight_scaled6 IS NOT NULL AND supplier_weight_scaled6 % 10000 != 0)
                   OR (internal_gross_scaled4 IS NOT NULL AND internal_gross_scaled4 % 100 != 0)
                   OR (supplier_gross_scaled4 IS NOT NULL AND supplier_gross_scaled4 % 100 != 0)
                   OR (diff_gross_scaled4 IS NOT NULL AND diff_gross_scaled4 % 100 != 0);
                """,
                transaction: tx,
                cancellationToken: ct))).ToList();

        if (reconItemsToRound.Count > 0)
        {
            await using SqliteCommand updateReconItemCmd = conn.CreateCommand();
            updateReconItemCmd.Transaction = tx;
            updateReconItemCmd.CommandText = """
                UPDATE reconciliation_items
                SET internal_qty_scaled6 = @iQty,
                    supplier_qty_scaled6 = @sQty,
                    internal_weight_scaled6 = @iWeight,
                    supplier_weight_scaled6 = @sWeight,
                    internal_gross_scaled4 = @iGross,
                    supplier_gross_scaled4 = @sGross,
                    diff_gross_scaled4 = @dGross
                WHERE id = @id;
                """;
            SqliteParameter pIQty = updateReconItemCmd.Parameters.Add("@iQty", SqliteType.Integer);
            SqliteParameter pSQty = updateReconItemCmd.Parameters.Add("@sQty", SqliteType.Integer);
            SqliteParameter pIWeight = updateReconItemCmd.Parameters.Add("@iWeight", SqliteType.Integer);
            SqliteParameter pSWeight = updateReconItemCmd.Parameters.Add("@sWeight", SqliteType.Integer);
            SqliteParameter pIGross = updateReconItemCmd.Parameters.Add("@iGross", SqliteType.Integer);
            SqliteParameter pSGross = updateReconItemCmd.Parameters.Add("@sGross", SqliteType.Integer);
            SqliteParameter pDGross = updateReconItemCmd.Parameters.Add("@dGross", SqliteType.Integer);
            SqliteParameter pId = updateReconItemCmd.Parameters.Add("@id", SqliteType.Integer);

            foreach (V5ReconItemRow ri in reconItemsToRound)
            {
                ct.ThrowIfCancellationRequested();
                long? newIQty = ri.InternalQtyScaled6.HasValue ? FinanceMath.ToScaled6(FinanceMath.FromScaled6(ri.InternalQtyScaled6.Value)) : null;
                long? newSQty = ri.SupplierQtyScaled6.HasValue ? FinanceMath.ToScaled6(FinanceMath.FromScaled6(ri.SupplierQtyScaled6.Value)) : null;
                long? newIWeight = ri.InternalWeightScaled6.HasValue ? FinanceMath.ToScaled6(FinanceMath.FromScaled6(ri.InternalWeightScaled6.Value)) : null;
                long? newSWeight = ri.SupplierWeightScaled6.HasValue ? FinanceMath.ToScaled6(FinanceMath.FromScaled6(ri.SupplierWeightScaled6.Value)) : null;
                long? newIGross = ri.InternalGrossScaled4.HasValue ? FinanceMath.ToScaled4(FinanceMath.FromScaled4(ri.InternalGrossScaled4.Value)) : null;
                long? newSGross = ri.SupplierGrossScaled4.HasValue ? FinanceMath.ToScaled4(FinanceMath.FromScaled4(ri.SupplierGrossScaled4.Value)) : null;
                long? newDGross = newIGross.HasValue && newSGross.HasValue
                    ? checked(newSGross.Value - newIGross.Value)
                    : newSGross.HasValue
                        ? newSGross.Value
                        : newIGross.HasValue
                            ? checked(-newIGross.Value)
                            : ri.DiffGrossScaled4.HasValue
                                ? FinanceMath.ToScaled4(FinanceMath.FromScaled4(ri.DiffGrossScaled4.Value))
                                : null;

                pIQty.Value = newIQty.HasValue ? newIQty.Value : DBNull.Value;
                pSQty.Value = newSQty.HasValue ? newSQty.Value : DBNull.Value;
                pIWeight.Value = newIWeight.HasValue ? newIWeight.Value : DBNull.Value;
                pSWeight.Value = newSWeight.HasValue ? newSWeight.Value : DBNull.Value;
                pIGross.Value = newIGross.HasValue ? newIGross.Value : DBNull.Value;
                pSGross.Value = newSGross.HasValue ? newSGross.Value : DBNull.Value;
                pDGross.Value = newDGross.HasValue ? newDGross.Value : DBNull.Value;
                pId.Value = ri.Id;
                await updateReconItemCmd.ExecuteNonQueryAsync(ct);
            }
        }

        // 6. 归整全部历史对账会话的容差、双方总额与净差额至 2 位小数（保持 净差额 = 供方总额 - 我方总额）
        List<V5ReconSessionRow> reconSessionsToRound = (await conn.QueryAsync<V5ReconSessionRow>(
            new CommandDefinition(
                """
                SELECT id AS Id,
                       tolerance_amount_scaled4 AS ToleranceAmountScaled4,
                       internal_gross_total_scaled4 AS InternalGrossTotalScaled4,
                       supplier_gross_total_scaled4 AS SupplierGrossTotalScaled4,
                       diff_gross_total_scaled4 AS DiffGrossTotalScaled4
                FROM reconciliation_sessions
                WHERE tolerance_amount_scaled4 % 100 != 0
                   OR internal_gross_total_scaled4 % 100 != 0
                   OR supplier_gross_total_scaled4 % 100 != 0
                   OR diff_gross_total_scaled4 % 100 != 0;
                """,
                transaction: tx,
                cancellationToken: ct))).ToList();

        if (reconSessionsToRound.Count > 0)
        {
            await using SqliteCommand updateSessionCmd = conn.CreateCommand();
            updateSessionCmd.Transaction = tx;
            updateSessionCmd.CommandText = """
                UPDATE reconciliation_sessions
                SET tolerance_amount_scaled4 = @tol,
                    internal_gross_total_scaled4 = @intGross,
                    supplier_gross_total_scaled4 = @supGross,
                    diff_gross_total_scaled4 = @diffGross
                WHERE id = @id;
                """;
            SqliteParameter pTol = updateSessionCmd.Parameters.Add("@tol", SqliteType.Integer);
            SqliteParameter pIntGross = updateSessionCmd.Parameters.Add("@intGross", SqliteType.Integer);
            SqliteParameter pSupGross = updateSessionCmd.Parameters.Add("@supGross", SqliteType.Integer);
            SqliteParameter pDiffGross = updateSessionCmd.Parameters.Add("@diffGross", SqliteType.Integer);
            SqliteParameter pId = updateSessionCmd.Parameters.Add("@id", SqliteType.Integer);

            foreach (V5ReconSessionRow rs in reconSessionsToRound)
            {
                ct.ThrowIfCancellationRequested();
                long newTol = FinanceMath.ToScaled4(FinanceMath.FromScaled4(rs.ToleranceAmountScaled4));
                long newIntGross = FinanceMath.ToScaled4(FinanceMath.FromScaled4(rs.InternalGrossTotalScaled4));
                long newSupGross = FinanceMath.ToScaled4(FinanceMath.FromScaled4(rs.SupplierGrossTotalScaled4));
                long newDiffGross = checked(newSupGross - newIntGross);

                pTol.Value = newTol;
                pIntGross.Value = newIntGross;
                pSupGross.Value = newSupGross;
                pDiffGross.Value = newDiffGross;
                pId.Value = rs.Id;
                await updateSessionCmd.ExecuteNonQueryAsync(ct);
            }
        }

        // 7. 归整系统默认对账容差配置至 2 位小数（若存在超过 2 位的小数残值）
        string? tolStr = await conn.ExecuteScalarAsync<string?>(
            new CommandDefinition(
                "SELECT setting_value FROM app_settings WHERE setting_key = 'tolerance_amount_scaled4';",
                transaction: tx,
                cancellationToken: ct));

        if (!string.IsNullOrWhiteSpace(tolStr) && long.TryParse(tolStr, out long rawTol) && rawTol % 100 != 0)
        {
            long roundedTol = FinanceMath.ToScaled4(FinanceMath.FromScaled4(rawTol));
            await conn.ExecuteAsync(
                new CommandDefinition(
                    "UPDATE app_settings SET setting_value = @Val, updated_at = @Now WHERE setting_key = 'tolerance_amount_scaled4';",
                    new { Val = roundedTol.ToString(CultureInfo.InvariantCulture), Now = SqliteEnumMapper.NowIso() },
                    transaction: tx,
                    cancellationToken: ct));
        }
    }

    private sealed class V5PurchaseItemRow
    {
        public long Id { get; set; }
        public string DocDate { get; set; } = string.Empty;
        public string SupplierName { get; set; } = string.Empty;
        public string? WarehouseName { get; set; }
        public string MaterialName { get; set; } = string.Empty;
        public string Spec { get; set; } = string.Empty;
        public string Unit { get; set; } = "件";
        public long QuantityScaled6 { get; set; }
        public long? DeliveryWeightScaled6 { get; set; }
        public string RefDocNo { get; set; } = string.Empty;
        public string? Remark { get; set; }
    }

    private sealed class V5RevisionRow
    {
        public long Id { get; set; }
        public string DocDate { get; set; } = string.Empty;
        public string SupplierName { get; set; } = string.Empty;
        public string? PrevWarehouseName { get; set; }
        public string MaterialName { get; set; } = string.Empty;
        public string Spec { get; set; } = string.Empty;
        public string PrevUnit { get; set; } = "件";
        public long PrevQuantityScaled6 { get; set; }
        public long? PrevDeliveryWeightScaled6 { get; set; }
        public string RefDocNo { get; set; } = string.Empty;
        public string? PrevRemark { get; set; }
    }

    private sealed class V5PriceRuleRow
    {
        public long Id { get; set; }
        public string PricingMode { get; set; } = "WEIGHT_CAPPED_KG";
        public long DrawingWeightScaled6 { get; set; }
        public long? UnitPriceScaled6 { get; set; }
    }

    private sealed class V5CalcRow
    {
        public long PurchaseItemId { get; set; }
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
        public long NetAmountScaled4 { get; set; }
        public long TaxAmountScaled4 { get; set; }
        public long GrossAmountScaled4 { get; set; }
    }

    private sealed class V5ReconItemRow
    {
        public long Id { get; set; }
        public long? InternalQtyScaled6 { get; set; }
        public long? SupplierQtyScaled6 { get; set; }
        public long? InternalWeightScaled6 { get; set; }
        public long? SupplierWeightScaled6 { get; set; }
        public long? InternalGrossScaled4 { get; set; }
        public long? SupplierGrossScaled4 { get; set; }
        public long? DiffGrossScaled4 { get; set; }
    }

    private sealed class V5ReconSessionRow
    {
        public long Id { get; set; }
        public long ToleranceAmountScaled4 { get; set; }
        public long InternalGrossTotalScaled4 { get; set; }
        public long SupplierGrossTotalScaled4 { get; set; }
        public long DiffGrossTotalScaled4 { get; set; }
    }

    /// <summary>
    /// Schema v6 迁移：
    /// 1. 重建 purchase_items 扩展 calc_status CHECK 约束，新增 PRICING_MODE_MISMATCH（计价模式冲突阻断核算）；
    /// 2. 重建 reconciliation_items 将 purchase_item_id 外键改为 ON DELETE SET NULL（允许撤销仅进入过对账草稿的未锁定批次）；
    /// 3. 补齐 9 个核心外键与高频查询索引，消除大表全扫描与 O(N×M) 级联删除。
    /// </summary>
    private const string MigrationV6Sql = """
        DROP TRIGGER IF EXISTS trg_purchase_items_fts_ai;
        DROP TRIGGER IF EXISTS trg_purchase_items_fts_ad;
        DROP TRIGGER IF EXISTS trg_purchase_items_fts_au;

        CREATE TABLE purchase_items_v6 (
            id                          INTEGER PRIMARY KEY AUTOINCREMENT,
            voucher_id                  INTEGER NOT NULL REFERENCES purchase_vouchers(id) ON DELETE CASCADE,
            import_batch_id             INTEGER NOT NULL REFERENCES import_batches(id),
            line_order                  INTEGER NOT NULL,
            source_row_no               INTEGER NOT NULL,
            warehouse_name              TEXT,
            material_name               TEXT NOT NULL,
            spec                        TEXT NOT NULL DEFAULT '',
            unit                        TEXT NOT NULL DEFAULT '件',
            quantity_scaled6            INTEGER NOT NULL,
            delivery_weight_scaled6     INTEGER,
            ref_doc_no                  TEXT NOT NULL DEFAULT '',
            ref_year_month              TEXT,
            remark                      TEXT,
            business_key                TEXT NOT NULL UNIQUE,
            content_fingerprint         TEXT NOT NULL,
            calc_status                 TEXT NOT NULL DEFAULT 'PENDING'
                                        CHECK (calc_status IN ('PENDING','CALCULATED','MISSING_MATERIAL','MISSING_PRICE','MISSING_WEIGHT','NO_VALID_PRICE','CONFLICT_PRICE','PRICING_MODE_MISMATCH')),
            reconcile_status            TEXT NOT NULL DEFAULT 'UNRECONCILED'
                                        CHECK (reconcile_status IN ('UNRECONCILED','MATCHED','MATCHED_TOLERANCE','DISCREPANCY')),
            is_locked                   INTEGER NOT NULL DEFAULT 0,
            created_at                  TEXT NOT NULL,
            updated_at                  TEXT NOT NULL,
            last_updated_batch_id       INTEGER REFERENCES import_batches(id),
            pricing_mode                TEXT CHECK (pricing_mode IS NULL OR pricing_mode IN ('WEIGHT_CAPPED_KG', 'FIXED_UNIT_PRICE'))
        );

        INSERT INTO purchase_items_v6 (
            id, voucher_id, import_batch_id, line_order, source_row_no, warehouse_name,
            material_name, spec, unit, quantity_scaled6, delivery_weight_scaled6, ref_doc_no,
            ref_year_month, remark, business_key, content_fingerprint, calc_status, reconcile_status,
            is_locked, created_at, updated_at, last_updated_batch_id, pricing_mode
        )
        SELECT
            id, voucher_id, import_batch_id, line_order, source_row_no, warehouse_name,
            material_name, spec, unit, quantity_scaled6, delivery_weight_scaled6, ref_doc_no,
            ref_year_month, remark, business_key, content_fingerprint, calc_status, reconcile_status,
            is_locked, created_at, updated_at, last_updated_batch_id, pricing_mode
        FROM purchase_items;

        DROP TABLE purchase_items;
        ALTER TABLE purchase_items_v6 RENAME TO purchase_items;

        CREATE INDEX IF NOT EXISTS idx_items_voucher             ON purchase_items (voucher_id, line_order);
        CREATE INDEX IF NOT EXISTS idx_items_batch               ON purchase_items (import_batch_id);
        CREATE INDEX IF NOT EXISTS idx_items_spec                ON purchase_items (spec);
        CREATE INDEX IF NOT EXISTS idx_items_ref_month           ON purchase_items (ref_year_month);
        CREATE INDEX IF NOT EXISTS idx_items_calc_status         ON purchase_items (calc_status);
        CREATE INDEX IF NOT EXISTS idx_items_last_updated_batch  ON purchase_items (last_updated_batch_id);
        CREATE INDEX IF NOT EXISTS idx_items_voucher_calc_batch  ON purchase_items (voucher_id, calc_status, import_batch_id);
        CREATE INDEX IF NOT EXISTS idx_items_reconcile_status    ON purchase_items (reconcile_status, is_locked);

        INSERT INTO purchase_items_fts(purchase_items_fts) VALUES('rebuild');

        CREATE TRIGGER IF NOT EXISTS trg_purchase_items_fts_ai
        AFTER INSERT ON purchase_items
        BEGIN
            INSERT INTO purchase_items_fts(rowid, ref_doc_no, material_name, spec)
            VALUES (NEW.id, NEW.ref_doc_no, NEW.material_name, NEW.spec);
        END;

        CREATE TRIGGER IF NOT EXISTS trg_purchase_items_fts_ad
        AFTER DELETE ON purchase_items
        BEGIN
            INSERT INTO purchase_items_fts(purchase_items_fts, rowid, ref_doc_no, material_name, spec)
            VALUES ('delete', OLD.id, OLD.ref_doc_no, OLD.material_name, OLD.spec);
        END;

        CREATE TRIGGER IF NOT EXISTS trg_purchase_items_fts_au
        AFTER UPDATE OF ref_doc_no, material_name, spec ON purchase_items
        BEGIN
            INSERT INTO purchase_items_fts(purchase_items_fts, rowid, ref_doc_no, material_name, spec)
            VALUES ('delete', OLD.id, OLD.ref_doc_no, OLD.material_name, OLD.spec);
            INSERT INTO purchase_items_fts(rowid, ref_doc_no, material_name, spec)
            VALUES (NEW.id, NEW.ref_doc_no, NEW.material_name, NEW.spec);
        END;

        CREATE TABLE reconciliation_items_v6 (
            id                          INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id                  INTEGER NOT NULL REFERENCES reconciliation_sessions(id) ON DELETE CASCADE,
            match_type                  TEXT NOT NULL CHECK (match_type IN ('EXACT_KEY','FALLBACK_KEY','UNMATCHED')),
            match_status                TEXT NOT NULL CHECK (match_status IN (
                                            'MATCHED','MATCHED_TOLERANCE','QTY_DIFF','WEIGHT_DIFF',
                                            'DEVIATION_DIFF','PRICE_OR_AMOUNT_DIFF','SUPPLIER_ONLY','INTERNAL_ONLY','DUPLICATE_IN_FILE'
                                        )),
            purchase_item_id            INTEGER REFERENCES purchase_items(id) ON DELETE SET NULL,
            supplier_row_no             INTEGER,
            business_key                TEXT,
            doc_no                      TEXT,
            ref_doc_no                  TEXT,
            material_name               TEXT,
            spec                        TEXT,
            internal_qty_scaled6        INTEGER,
            supplier_qty_scaled6        INTEGER,
            internal_weight_scaled6     INTEGER,
            supplier_weight_scaled6     INTEGER,
            internal_gross_scaled4      INTEGER,
            supplier_gross_scaled4      INTEGER,
            diff_gross_scaled4          INTEGER,
            diff_summary                TEXT,
            detail_json                 TEXT,
            resolution_note             TEXT
        );

        INSERT INTO reconciliation_items_v6 (
            id, session_id, match_type, match_status, purchase_item_id, supplier_row_no,
            business_key, doc_no, ref_doc_no, material_name, spec, internal_qty_scaled6,
            supplier_qty_scaled6, internal_weight_scaled6, supplier_weight_scaled6,
            internal_gross_scaled4, supplier_gross_scaled4, diff_gross_scaled4,
            diff_summary, detail_json, resolution_note
        )
        SELECT
            id, session_id, match_type, match_status, purchase_item_id, supplier_row_no,
            business_key, doc_no, ref_doc_no, material_name, spec, internal_qty_scaled6,
            supplier_qty_scaled6, internal_weight_scaled6, supplier_weight_scaled6,
            internal_gross_scaled4, supplier_gross_scaled4, diff_gross_scaled4,
            diff_summary, detail_json, resolution_note
        FROM reconciliation_items;

        DROP TABLE reconciliation_items;
        ALTER TABLE reconciliation_items_v6 RENAME TO reconciliation_items;

        CREATE INDEX IF NOT EXISTS idx_recon_items_session          ON reconciliation_items (session_id, match_status);
        CREATE INDEX IF NOT EXISTS idx_recon_items_purchase_item    ON reconciliation_items (purchase_item_id);
        CREATE INDEX IF NOT EXISTS idx_revisions_item               ON purchase_item_revisions (purchase_item_id);
        CREATE INDEX IF NOT EXISTS idx_calc_price_rule              ON purchase_calculations (price_rule_id);
        CREATE INDEX IF NOT EXISTS idx_price_rules_material         ON material_price_rules (material_id, is_voided);
        CREATE INDEX IF NOT EXISTS idx_price_rules_batch            ON material_price_rules (import_batch_id);
        CREATE INDEX IF NOT EXISTS idx_vouchers_date_docno          ON purchase_vouchers (doc_date DESC, doc_no DESC, id);
        CREATE INDEX IF NOT EXISTS idx_vouchers_supplier_date_docno ON purchase_vouchers (supplier_id, doc_date DESC, doc_no DESC, id);
        CREATE INDEX IF NOT EXISTS idx_supplier_aliases_supplier    ON supplier_aliases (supplier_id);
        CREATE INDEX IF NOT EXISTS idx_recon_sessions_supplier      ON reconciliation_sessions (supplier_id);
        """;

    private const string MigrationV4Sql = """
        ALTER TABLE purchase_items ADD COLUMN pricing_mode TEXT
            CHECK (pricing_mode IS NULL OR pricing_mode IN ('WEIGHT_CAPPED_KG', 'FIXED_UNIT_PRICE'));
        ALTER TABLE purchase_item_revisions ADD COLUMN prev_pricing_mode TEXT;
        """;

    private const string MigrationV3Sql = """
        CREATE INDEX IF NOT EXISTS idx_items_reconcile_status
            ON purchase_items (reconcile_status, is_locked);

        CREATE VIRTUAL TABLE IF NOT EXISTS purchase_items_fts USING fts5(
            ref_doc_no,
            material_name,
            spec,
            content='purchase_items',
            content_rowid='id',
            tokenize='trigram'
        );

        INSERT INTO purchase_items_fts(rowid, ref_doc_no, material_name, spec)
        SELECT id, ref_doc_no, material_name, spec
        FROM purchase_items;

        CREATE TRIGGER IF NOT EXISTS trg_purchase_items_fts_ai
        AFTER INSERT ON purchase_items
        BEGIN
            INSERT INTO purchase_items_fts(rowid, ref_doc_no, material_name, spec)
            VALUES (NEW.id, NEW.ref_doc_no, NEW.material_name, NEW.spec);
        END;

        CREATE TRIGGER IF NOT EXISTS trg_purchase_items_fts_ad
        AFTER DELETE ON purchase_items
        BEGIN
            INSERT INTO purchase_items_fts(purchase_items_fts, rowid, ref_doc_no, material_name, spec)
            VALUES ('delete', OLD.id, OLD.ref_doc_no, OLD.material_name, OLD.spec);
        END;

        CREATE TRIGGER IF NOT EXISTS trg_purchase_items_fts_au
        AFTER UPDATE OF ref_doc_no, material_name, spec ON purchase_items
        BEGIN
            INSERT INTO purchase_items_fts(purchase_items_fts, rowid, ref_doc_no, material_name, spec)
            VALUES ('delete', OLD.id, OLD.ref_doc_no, OLD.material_name, OLD.spec);
            INSERT INTO purchase_items_fts(rowid, ref_doc_no, material_name, spec)
            VALUES (NEW.id, NEW.ref_doc_no, NEW.material_name, NEW.spec);
        END;
        """;

    private const string MigrationV2Sql = """
        ALTER TABLE purchase_items ADD COLUMN last_updated_batch_id INTEGER REFERENCES import_batches(id);

        CREATE TABLE IF NOT EXISTS purchase_item_revisions (
            id                              INTEGER PRIMARY KEY AUTOINCREMENT,
            purchase_item_id                INTEGER NOT NULL REFERENCES purchase_items(id) ON DELETE CASCADE,
            overwritten_by_batch_id         INTEGER NOT NULL REFERENCES import_batches(id),
            prev_last_updated_batch_id      INTEGER,
            prev_warehouse_name             TEXT,
            prev_unit                       TEXT NOT NULL,
            prev_quantity_scaled6           INTEGER NOT NULL,
            prev_delivery_weight_scaled6    INTEGER,
            prev_ref_year_month             TEXT,
            prev_remark                     TEXT,
            prev_content_fingerprint        TEXT NOT NULL,
            overwritten_at                  TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_revisions_batch
            ON purchase_item_revisions (overwritten_by_batch_id, purchase_item_id);
        CREATE INDEX IF NOT EXISTS idx_items_last_updated_batch
            ON purchase_items (last_updated_batch_id);
        CREATE INDEX IF NOT EXISTS idx_items_voucher_calc_batch
            ON purchase_items (voucher_id, calc_status, import_batch_id);
        """;

    private const string InitialSchemaSql = """
        CREATE TABLE IF NOT EXISTS import_batches (
            id              INTEGER PRIMARY KEY AUTOINCREMENT,
            batch_no        TEXT NOT NULL UNIQUE,
            batch_type      TEXT NOT NULL CHECK (batch_type IN ('PURCHASE', 'MATERIAL')),
            source_file     TEXT NOT NULL,
            file_sha256     TEXT NOT NULL,
            voucher_count   INTEGER NOT NULL DEFAULT 0,
            total_rows      INTEGER NOT NULL DEFAULT 0,
            inserted_rows   INTEGER NOT NULL DEFAULT 0,
            updated_rows    INTEGER NOT NULL DEFAULT 0,
            skipped_rows    INTEGER NOT NULL DEFAULT 0,
            status          TEXT NOT NULL DEFAULT 'ACTIVE' CHECK (status IN ('ACTIVE', 'REVERTED')),
            imported_at     TEXT NOT NULL,
            remark          TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_batches_sha256
            ON import_batches (batch_type, file_sha256, status);

        CREATE TABLE IF NOT EXISTS suppliers (
            id              INTEGER PRIMARY KEY AUTOINCREMENT,
            supplier_code   TEXT UNIQUE,
            canonical_name  TEXT NOT NULL UNIQUE,
            is_active       INTEGER NOT NULL DEFAULT 1,
            created_at      TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS supplier_aliases (
            id              INTEGER PRIMARY KEY AUTOINCREMENT,
            supplier_id     INTEGER NOT NULL REFERENCES suppliers(id) ON DELETE CASCADE,
            alias_name      TEXT NOT NULL UNIQUE,
            created_at      TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS materials (
            id              INTEGER PRIMARY KEY AUTOINCREMENT,
            spec_code       TEXT NOT NULL UNIQUE,
            material_name   TEXT NOT NULL,
            unit            TEXT NOT NULL DEFAULT '件',
            updated_at      TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS material_price_rules (
            id                      INTEGER PRIMARY KEY AUTOINCREMENT,
            source_seq_no           TEXT,
            issue_date              TEXT,
            supplier_id             INTEGER NOT NULL REFERENCES suppliers(id),
            material_id             INTEGER NOT NULL REFERENCES materials(id),
            raw_spec_text           TEXT NOT NULL,
            pricing_mode            TEXT NOT NULL DEFAULT 'WEIGHT_CAPPED_KG'
                                    CHECK (pricing_mode IN ('WEIGHT_CAPPED_KG', 'FIXED_UNIT_PRICE')),
            drawing_weight_scaled6  INTEGER NOT NULL DEFAULT 0,
            unit_price_scaled6      INTEGER,
            tax_rate_scaled6        INTEGER NOT NULL,
            effective_from          TEXT NOT NULL,
            effective_to            TEXT NOT NULL,
            price_remark            TEXT,
            supplier_agreed         TEXT,
            agreed_at               TEXT,
            confirm_remark          TEXT,
            is_voided               INTEGER NOT NULL DEFAULT 0,
            import_batch_id         INTEGER REFERENCES import_batches(id),
            created_at              TEXT NOT NULL,
            CHECK (effective_from <= effective_to),
            CHECK (drawing_weight_scaled6 >= 0),
            CHECK (unit_price_scaled6 IS NULL OR unit_price_scaled6 >= 0),
            CHECK (tax_rate_scaled6 >= 0)
        );
        CREATE INDEX IF NOT EXISTS idx_price_lookup
            ON material_price_rules (supplier_id, material_id, is_voided, effective_from, effective_to);

        CREATE TABLE IF NOT EXISTS purchase_vouchers (
            id                  INTEGER PRIMARY KEY AUTOINCREMENT,
            doc_no              TEXT NOT NULL UNIQUE,
            doc_date            TEXT NOT NULL,
            doc_type            TEXT,
            supplier_id         INTEGER NOT NULL REFERENCES suppliers(id),
            settlement_unit     TEXT,
            invoice_no          TEXT,
            audit_status        TEXT,
            maker               TEXT,
            auditor             TEXT,
            summary             TEXT,
            first_batch_id      INTEGER NOT NULL REFERENCES import_batches(id),
            created_at          TEXT NOT NULL,
            updated_at          TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_vouchers_supplier_date
            ON purchase_vouchers (supplier_id, doc_date);
        CREATE INDEX IF NOT EXISTS idx_vouchers_date
            ON purchase_vouchers (doc_date);

        CREATE TABLE IF NOT EXISTS purchase_items (
            id                          INTEGER PRIMARY KEY AUTOINCREMENT,
            voucher_id                  INTEGER NOT NULL REFERENCES purchase_vouchers(id) ON DELETE CASCADE,
            import_batch_id             INTEGER NOT NULL REFERENCES import_batches(id),
            line_order                  INTEGER NOT NULL,
            source_row_no               INTEGER NOT NULL,
            warehouse_name              TEXT,
            material_name               TEXT NOT NULL,
            spec                        TEXT NOT NULL DEFAULT '',
            unit                        TEXT NOT NULL DEFAULT '件',
            quantity_scaled6            INTEGER NOT NULL,
            delivery_weight_scaled6     INTEGER,
            ref_doc_no                  TEXT NOT NULL DEFAULT '',
            ref_year_month              TEXT,
            remark                      TEXT,
            business_key                TEXT NOT NULL UNIQUE,
            content_fingerprint         TEXT NOT NULL,
            calc_status                 TEXT NOT NULL DEFAULT 'PENDING'
                                        CHECK (calc_status IN ('PENDING','CALCULATED','MISSING_MATERIAL','MISSING_PRICE','MISSING_WEIGHT','NO_VALID_PRICE','CONFLICT_PRICE')),
            reconcile_status            TEXT NOT NULL DEFAULT 'UNRECONCILED'
                                        CHECK (reconcile_status IN ('UNRECONCILED','MATCHED','MATCHED_TOLERANCE','DISCREPANCY')),
            is_locked                   INTEGER NOT NULL DEFAULT 0,
            created_at                  TEXT NOT NULL,
            updated_at                  TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_items_voucher     ON purchase_items (voucher_id, line_order);
        CREATE INDEX IF NOT EXISTS idx_items_batch       ON purchase_items (import_batch_id);
        CREATE INDEX IF NOT EXISTS idx_items_spec        ON purchase_items (spec);
        CREATE INDEX IF NOT EXISTS idx_items_ref_month   ON purchase_items (ref_year_month);
        CREATE INDEX IF NOT EXISTS idx_items_calc_status ON purchase_items (calc_status);

        CREATE TABLE IF NOT EXISTS purchase_calculations (
            purchase_item_id                INTEGER PRIMARY KEY REFERENCES purchase_items(id) ON DELETE CASCADE,
            price_rule_id                   INTEGER NOT NULL REFERENCES material_price_rules(id),
            price_match_source              TEXT NOT NULL CHECK (price_match_source IN ('REF_DOC_MONTH','DOC_DATE','MANUAL')),
            price_match_key                 TEXT NOT NULL,
            applied_pricing_mode            TEXT NOT NULL,
            applied_drawing_weight_scaled6  INTEGER NOT NULL,
            billable_unit_weight_scaled6    INTEGER NOT NULL,
            unit_weight_deviation_scaled6   INTEGER,
            is_overweight_capped            INTEGER NOT NULL DEFAULT 0,
            applied_unit_price_scaled6      INTEGER NOT NULL,
            computed_unit_price_exact       TEXT NOT NULL,
            applied_tax_rate_scaled6        INTEGER NOT NULL,
            net_amount_scaled4              INTEGER NOT NULL,
            tax_amount_scaled4              INTEGER NOT NULL,
            gross_amount_scaled4            INTEGER NOT NULL,
            calculated_at                   TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS reconciliation_sessions (
            id                              INTEGER PRIMARY KEY AUTOINCREMENT,
            session_no                      TEXT NOT NULL UNIQUE,
            supplier_id                     INTEGER NOT NULL REFERENCES suppliers(id),
            date_from                       TEXT NOT NULL,
            date_to                         TEXT NOT NULL,
            supplier_file_name              TEXT NOT NULL,
            supplier_file_sha256            TEXT NOT NULL,
            tolerance_amount_scaled4        INTEGER NOT NULL DEFAULT 0,
            internal_count                  INTEGER NOT NULL,
            supplier_count                  INTEGER NOT NULL,
            matched_count                   INTEGER NOT NULL,
            tolerance_matched_count         INTEGER NOT NULL DEFAULT 0,
            discrepancy_count               INTEGER NOT NULL,
            internal_gross_total_scaled4    INTEGER NOT NULL,
            supplier_gross_total_scaled4    INTEGER NOT NULL,
            diff_gross_total_scaled4        INTEGER NOT NULL,
            status                          TEXT NOT NULL DEFAULT 'DRAFT' CHECK (status IN ('DRAFT','CONFIRMED')),
            created_at                      TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS reconciliation_items (
            id                          INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id                  INTEGER NOT NULL REFERENCES reconciliation_sessions(id) ON DELETE CASCADE,
            match_type                  TEXT NOT NULL CHECK (match_type IN ('EXACT_KEY','FALLBACK_KEY','UNMATCHED')),
            match_status                TEXT NOT NULL CHECK (match_status IN (
                                            'MATCHED','MATCHED_TOLERANCE','QTY_DIFF','WEIGHT_DIFF',
                                            'DEVIATION_DIFF','PRICE_OR_AMOUNT_DIFF','SUPPLIER_ONLY','INTERNAL_ONLY','DUPLICATE_IN_FILE'
                                        )),
            purchase_item_id            INTEGER REFERENCES purchase_items(id),
            supplier_row_no             INTEGER,
            business_key                TEXT,
            doc_no                      TEXT,
            ref_doc_no                  TEXT,
            material_name               TEXT,
            spec                        TEXT,
            internal_qty_scaled6        INTEGER,
            supplier_qty_scaled6        INTEGER,
            internal_weight_scaled6     INTEGER,
            supplier_weight_scaled6     INTEGER,
            internal_gross_scaled4      INTEGER,
            supplier_gross_scaled4      INTEGER,
            diff_gross_scaled4          INTEGER,
            diff_summary                TEXT,
            detail_json                 TEXT,
            resolution_note             TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_recon_items_session
            ON reconciliation_items (session_id, match_status);

        CREATE TABLE IF NOT EXISTS audit_logs (
            id              INTEGER PRIMARY KEY AUTOINCREMENT,
            action_type     TEXT NOT NULL,
            target_ref      TEXT,
            summary         TEXT NOT NULL,
            created_at      TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS app_settings (
            setting_key     TEXT PRIMARY KEY,
            setting_value   TEXT NOT NULL,
            updated_at      TEXT NOT NULL
        );
        """;
}
