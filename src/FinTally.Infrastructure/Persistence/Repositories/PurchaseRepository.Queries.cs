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
            conditions.Add("(pi.import_batch_id = @ImportBatchId OR pi.last_updated_batch_id = @ImportBatchId)");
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
            string kw = filter.Keyword.Replace("\0", string.Empty).Trim();
            if (!string.IsNullOrEmpty(kw))
            {
                string escapedLike = kw.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
                if (kw.EnumerateRunes().Count() >= 3)
                {
                    // P2-9：>= 3 Unicode 字符关键词通过 FTS5 trigram 倒排索引 + 单据头表 UNION 驱动主键查找，彻底消除 10 万行全表扫描
                    string escapedPhrase = "\"" + kw.Replace("\"", "\"\"") + "\"";
                    conditions.Add(
                        """
                        pi.id IN (
                            SELECT rowid FROM purchase_items_fts WHERE purchase_items_fts MATCH @FtsKw
                            UNION
                            SELECT pi2.id FROM purchase_items pi2
                            INNER JOIN purchase_vouchers pv2 ON pv2.id = pi2.voucher_id
                            WHERE pv2.doc_no LIKE @Kw ESCAPE '\'
                        )
                        """);
                    parameters.Add("Kw", $"%{escapedLike}%");
                    parameters.Add("FtsKw", escapedPhrase);
                }
                else
                {
                    conditions.Add("(pv.doc_no LIKE @Kw ESCAPE '\\' OR pi.ref_doc_no LIKE @Kw ESCAPE '\\' OR pi.material_name LIKE @Kw ESCAPE '\\' OR pi.spec LIKE @Kw ESCAPE '\\')");
                    parameters.Add("Kw", $"%{escapedLike}%");
                }
            }
        }

        string whereClause = conditions.Count == 0
            ? string.Empty
            : "WHERE " + string.Join(" AND ", conditions);

        return (whereClause, parameters);
    }

}
