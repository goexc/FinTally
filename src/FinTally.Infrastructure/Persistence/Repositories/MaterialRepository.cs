using Dapper;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Entities;
using FinTally.Domain.ValueObjects;
using Microsoft.Data.Sqlite;

namespace FinTally.Infrastructure.Persistence.Repositories;

public sealed class MaterialRepository : IMaterialRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public MaterialRepository(ISqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<Material?> FindBySpecCodeAsync(string specCode, CancellationToken ct = default)
    {
        string normSpec = TextNormalizer.NormalizeKeySegment(specCode);
        if (string.IsNullOrEmpty(normSpec))
        {
            return null;
        }

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        return await session.Connection.QuerySingleOrDefaultAsync<Material>(
            new CommandDefinition(
                """
                SELECT id AS Id, spec_code AS SpecCode, material_name AS MaterialName,
                       unit AS Unit, updated_at AS UpdatedAt
                FROM materials
                WHERE spec_code = @SpecCode;
                """,
                new { SpecCode = normSpec },
                transaction: session.Transaction,
                cancellationToken: ct));
    }

    public async Task<Material> GetOrCreateAsync(
        string specCode,
        string materialName,
        string unit = "件",
        CancellationToken ct = default)
    {
        string normSpec = TextNormalizer.NormalizeKeySegment(specCode);
        string normName = TextNormalizer.NormalizeDisplay(materialName);
        string normUnit = string.IsNullOrWhiteSpace(unit) ? "件" : TextNormalizer.NormalizeDisplay(unit);

        if (string.IsNullOrEmpty(normSpec))
        {
            throw new ArgumentException("物料规格/图纸编号不能为空。", nameof(specCode));
        }

        Material? existing = await FindBySpecCodeAsync(normSpec, ct);
        if (existing is not null)
        {
            return existing;
        }

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        string now = SqliteEnumMapper.NowIso();

        long id = await session.Connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                INSERT INTO materials (spec_code, material_name, unit, updated_at)
                VALUES (@SpecCode, @MaterialName, @Unit, @UpdatedAt)
                RETURNING id;
                """,
                new { SpecCode = normSpec, MaterialName = normName, Unit = normUnit, UpdatedAt = now },
                transaction: session.Transaction,
                cancellationToken: ct));

        return new Material
        {
            Id = id,
            SpecCode = normSpec,
            MaterialName = normName,
            Unit = normUnit,
            UpdatedAt = now
        };
    }

    public async Task<int> InsertPriceRulesBatchAsync(
        IReadOnlyList<MaterialPriceRule> rules,
        CancellationToken ct = default)
    {
        if (rules.Count == 0)
        {
            return 0;
        }

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO material_price_rules (
                source_seq_no, issue_date, supplier_id, material_id, raw_spec_text,
                pricing_mode, drawing_weight_scaled6, unit_price_scaled6, tax_rate_scaled6,
                effective_from, effective_to, price_remark, supplier_agreed, agreed_at,
                confirm_remark, is_voided, import_batch_id, created_at
            ) VALUES (
                @seq, @issue, @sup, @mat, @rawSpec,
                @mode, @drawW, @price, @tax,
                @fromDate, @toDate, @pRemark, @agreed, @agreedAt,
                @cRemark, @voided, @batchId, @created
            );
            """;

        SqliteParameter pSeq = cmd.Parameters.Add("@seq", SqliteType.Text);
        SqliteParameter pIssue = cmd.Parameters.Add("@issue", SqliteType.Text);
        SqliteParameter pSup = cmd.Parameters.Add("@sup", SqliteType.Integer);
        SqliteParameter pMat = cmd.Parameters.Add("@mat", SqliteType.Integer);
        SqliteParameter pRawSpec = cmd.Parameters.Add("@rawSpec", SqliteType.Text);
        SqliteParameter pMode = cmd.Parameters.Add("@mode", SqliteType.Text);
        SqliteParameter pDrawW = cmd.Parameters.Add("@drawW", SqliteType.Integer);
        SqliteParameter pPrice = cmd.Parameters.Add("@price", SqliteType.Integer);
        SqliteParameter pTax = cmd.Parameters.Add("@tax", SqliteType.Integer);
        SqliteParameter pFrom = cmd.Parameters.Add("@fromDate", SqliteType.Text);
        SqliteParameter pTo = cmd.Parameters.Add("@toDate", SqliteType.Text);
        SqliteParameter pPRemark = cmd.Parameters.Add("@pRemark", SqliteType.Text);
        SqliteParameter pAgreed = cmd.Parameters.Add("@agreed", SqliteType.Text);
        SqliteParameter pAgreedAt = cmd.Parameters.Add("@agreedAt", SqliteType.Text);
        SqliteParameter pCRemark = cmd.Parameters.Add("@cRemark", SqliteType.Text);
        SqliteParameter pVoided = cmd.Parameters.Add("@voided", SqliteType.Integer);
        SqliteParameter pBatchId = cmd.Parameters.Add("@batchId", SqliteType.Integer);
        SqliteParameter pCreated = cmd.Parameters.Add("@created", SqliteType.Text);

        string now = SqliteEnumMapper.NowIso();
        int inserted = 0;

        foreach (MaterialPriceRule rule in rules)
        {
            ct.ThrowIfCancellationRequested();

            pSeq.Value = (object?)rule.SourceSeqNo ?? DBNull.Value;
            pIssue.Value = (object?)rule.IssueDate ?? DBNull.Value;
            pSup.Value = rule.SupplierId;
            pMat.Value = rule.MaterialId;
            pRawSpec.Value = rule.RawSpecText;
            pMode.Value = SqliteEnumMapper.ToDb(rule.PricingMode);
            pDrawW.Value = FinanceMath.ToScaled6(rule.DrawingWeight);
            pPrice.Value = rule.UnitPrice.HasValue
                ? FinanceMath.ToScaled6(rule.UnitPrice.Value)
                : DBNull.Value;
            pTax.Value = FinanceMath.ToScaled6TaxRate(rule.TaxRate);
            pFrom.Value = SqliteEnumMapper.ToDbDate(rule.EffectiveFrom);
            pTo.Value = SqliteEnumMapper.ToDbDate(rule.EffectiveTo);
            pPRemark.Value = (object?)rule.PriceRemark ?? DBNull.Value;
            pAgreed.Value = (object?)rule.SupplierAgreed ?? DBNull.Value;
            pAgreedAt.Value = (object?)rule.AgreedAt ?? DBNull.Value;
            pCRemark.Value = (object?)rule.ConfirmRemark ?? DBNull.Value;
            pVoided.Value = rule.IsVoided ? 1 : 0;
            pBatchId.Value = rule.ImportBatchId.HasValue ? rule.ImportBatchId.Value : DBNull.Value;
            pCreated.Value = string.IsNullOrEmpty(rule.CreatedAt) ? now : rule.CreatedAt;

            inserted += await cmd.ExecuteNonQueryAsync(ct);
        }

        if (ownsTx) await tx.CommitAsync(ct);
        return inserted;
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

    public async Task<int> UpdatePendingRulePricesBatchAsync(
        IReadOnlyList<(long RuleId, decimal UnitPrice, decimal TaxRate, decimal DrawingWeight, string? PriceRemark)> updates,
        CancellationToken ct = default)
    {
        if (updates.Count == 0) return 0;

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            int affected = 0;
            foreach ((long ruleId, decimal unitPrice, decimal taxRate, decimal drawingWeight, string? remark) in updates)
            {
                affected += await conn.ExecuteAsync(
                    new CommandDefinition(
                        """
                        UPDATE material_price_rules
                        SET unit_price_scaled6 = @Price,
                            tax_rate_scaled6 = @Tax,
                            drawing_weight_scaled6 = @DrawW,
                            price_remark = COALESCE(@Remark, price_remark)
                        WHERE id = @RuleId AND unit_price_scaled6 IS NULL AND is_voided = 0;
                        """,
                        new
                        {
                            RuleId = ruleId,
                            Price = FinanceMath.ToScaled6(unitPrice),
                            Tax = FinanceMath.ToScaled6TaxRate(taxRate),
                            DrawW = FinanceMath.ToScaled6(drawingWeight),
                            Remark = remark
                        },
                        transaction: tx,
                        cancellationToken: ct));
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

    public async Task<bool> UpdatePriceRuleAsync(MaterialPriceRuleUpdateRequest request, CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? conn.BeginTransaction(deferred: false);
        try
        {
            long lockedRef = await conn.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    """
                    SELECT COUNT(*)
                    FROM purchase_calculations pc
                    INNER JOIN purchase_items pi ON pi.id = pc.purchase_item_id
                    WHERE pc.price_rule_id = @RuleId AND pi.is_locked = 1;
                    """,
                    new { request.RuleId },
                    transaction: tx,
                    cancellationToken: ct));

            if (lockedRef > 0)
            {
                throw new InvalidOperationException($"该价格规则已被 {lockedRef} 条已核销锁定的历史账目引用，禁止直接修改！请新增新区间版本或先反核销。");
            }

            int rows = await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    UPDATE material_price_rules
                    SET pricing_mode = @Mode,
                        drawing_weight_scaled6 = @DrawW,
                        unit_price_scaled6 = @Price,
                        tax_rate_scaled6 = @Tax,
                        effective_from = @EffFrom,
                        effective_to = @EffTo,
                        price_remark = @Remark
                    WHERE id = @RuleId;
                    """,
                    new
                    {
                        request.RuleId,
                        Mode = SqliteEnumMapper.ToDb(request.PricingMode),
                        DrawW = FinanceMath.ToScaled6(request.DrawingWeight),
                        Price = FinanceMath.ToScaled6Nullable(request.UnitPrice),
                        Tax = FinanceMath.ToScaled6TaxRate(request.TaxRate),
                        EffFrom = SqliteEnumMapper.ToDbDate(request.EffectiveFrom),
                        EffTo = SqliteEnumMapper.ToDbDate(request.EffectiveTo),
                        Remark = request.PriceRemark
                    },
                    transaction: tx,
                    cancellationToken: ct));

            if (ownsTx) await tx.CommitAsync(ct);
            return rows > 0;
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

    public async Task<bool> SetPriceRuleVoidedAsync(long ruleId, bool isVoided, CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? conn.BeginTransaction(deferred: false);
        try
        {
            if (isVoided)
            {
                long lockedRef = await conn.ExecuteScalarAsync<long>(
                    new CommandDefinition(
                        """
                        SELECT COUNT(*)
                        FROM purchase_calculations pc
                        INNER JOIN purchase_items pi ON pi.id = pc.purchase_item_id
                        WHERE pc.price_rule_id = @RuleId AND pi.is_locked = 1;
                        """,
                        new { RuleId = ruleId },
                        transaction: tx,
                        cancellationToken: ct));
                if (lockedRef > 0)
                {
                    throw new InvalidOperationException($"该价格规则已被 {lockedRef} 条已核销锁定明细引用，禁止作废。");
                }
            }

            int rows = await conn.ExecuteAsync(
                new CommandDefinition(
                    "UPDATE material_price_rules SET is_voided = @Voided WHERE id = @RuleId;",
                    new { RuleId = ruleId, Voided = isVoided ? 1 : 0 },
                    transaction: tx,
                    cancellationToken: ct));

            if (ownsTx) await tx.CommitAsync(ct);
            return rows > 0;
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

    public async Task<bool> DeletePriceRuleAsync(long ruleId, CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? conn.BeginTransaction(deferred: false);
        try
        {
            long refCount = await conn.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    "SELECT COUNT(*) FROM purchase_calculations WHERE price_rule_id = @RuleId;",
                    new { RuleId = ruleId },
                    transaction: tx,
                    cancellationToken: ct));

            if (refCount > 0)
            {
                throw new InvalidOperationException($"该价格规则已被 {refCount} 条核算记录引用，禁止物理删除（可改为标记作废）。");
            }

            int rows = await conn.ExecuteAsync(
                new CommandDefinition(
                    "DELETE FROM material_price_rules WHERE id = @RuleId;",
                    new { RuleId = ruleId },
                    transaction: tx,
                    cancellationToken: ct));

            if (ownsTx) await tx.CommitAsync(ct);
            return rows > 0;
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

    public async Task<bool> CanRevertMaterialBatchAsync(long batchId, CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        long refCount = await session.Connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                SELECT COUNT(*)
                FROM purchase_calculations pc
                INNER JOIN material_price_rules r ON r.id = pc.price_rule_id
                WHERE r.import_batch_id = @BatchId;
                """,
                new { BatchId = batchId },
                transaction: session.Transaction,
                cancellationToken: ct));

        return refCount == 0;
    }

    public async Task<int> RevertMaterialBatchAsync(long batchId, CancellationToken ct = default)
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
                throw new InvalidOperationException("指定的物料导入批次不存在。");
            }

            if (!string.Equals(batchStatus, "ACTIVE", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("该物料导入批次已撤销，无需重复操作。");
            }

            long refCount = await conn.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    """
                    SELECT COUNT(*)
                    FROM purchase_calculations pc
                    INNER JOIN material_price_rules r ON r.id = pc.price_rule_id
                    WHERE r.import_batch_id = @BatchId;
                    """,
                    new { BatchId = batchId },
                    transaction: tx,
                    cancellationToken: ct));
            if (refCount > 0)
            {
                throw new InvalidOperationException("该物料批次中的价格规则已被财务核算结果引用，禁止撤销整批导入。");
            }

            int deleted = await conn.ExecuteAsync(
                new CommandDefinition(
                    "DELETE FROM material_price_rules WHERE import_batch_id = @BatchId;",
                    new { BatchId = batchId },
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
            if (ownsTx) { try { await tx.RollbackAsync(CancellationToken.None); } catch { } }
            throw;
        }
        finally
        {
            if (ownsTx) await tx.DisposeAsync();
        }
    }

    public async Task<IReadOnlyList<MaterialPriceRule>> GetActivePriceRulesAsync(
        long? supplierId = null,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        string sql = """
            SELECT id AS Id, source_seq_no AS SourceSeqNo, issue_date AS IssueDate,
                   supplier_id AS SupplierId, material_id AS MaterialId, raw_spec_text AS RawSpecText,
                   pricing_mode AS PricingMode, drawing_weight_scaled6 AS DrawingWeightScaled6,
                   unit_price_scaled6 AS UnitPriceScaled6, tax_rate_scaled6 AS TaxRateScaled6,
                   effective_from AS EffectiveFrom, effective_to AS EffectiveTo,
                   price_remark AS PriceRemark, supplier_agreed AS SupplierAgreed,
                   agreed_at AS AgreedAt, confirm_remark AS ConfirmRemark,
                   is_voided AS IsVoided, import_batch_id AS ImportBatchId, created_at AS CreatedAt
            FROM material_price_rules
            WHERE is_voided = 0
            """;

        if (supplierId.HasValue)
        {
            sql += " AND supplier_id = @SupplierId";
        }

        sql += " ORDER BY supplier_id, material_id, effective_from;";

        IEnumerable<PriceRuleRow> rows = await conn.QueryAsync<PriceRuleRow>(
            new CommandDefinition(sql, new { SupplierId = supplierId }, cancellationToken: ct));

        return rows.Select(r => r.ToEntity()).ToList();
    }

    public async Task<IReadOnlyList<MaterialPriceRuleView>> QueryPriceRuleViewsAsync(
        long? supplierId = null,
        string? keyword = null,
        bool includeVoided = false,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        var conditions = new List<string>();
        var parameters = new DynamicParameters();

        if (!includeVoided)
        {
            conditions.Add("r.is_voided = 0");
        }

        if (supplierId.HasValue)
        {
            conditions.Add("r.supplier_id = @SupplierId");
            parameters.Add("SupplierId", supplierId.Value);
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            string escaped = EscapeLikePattern(keyword.Trim());
            conditions.Add("(m.spec_code LIKE @Kw ESCAPE '\\' OR r.raw_spec_text LIKE @Kw ESCAPE '\\' OR m.material_name LIKE @Kw ESCAPE '\\' OR s.canonical_name LIKE @Kw ESCAPE '\\')");
            parameters.Add("Kw", $"%{escaped}%");
        }

        string where = conditions.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", conditions);

        string sql = $"""
            SELECT r.id AS RuleId,
                   r.source_seq_no AS SourceSeqNo,
                   r.issue_date AS IssueDate,
                   r.supplier_id AS SupplierId,
                   s.canonical_name AS SupplierName,
                   r.material_id AS MaterialId,
                   m.spec_code AS SpecCode,
                   r.raw_spec_text AS RawSpecText,
                   m.material_name AS MaterialName,
                   r.pricing_mode AS PricingMode,
                   r.drawing_weight_scaled6 AS DrawingWeightScaled6,
                   r.unit_price_scaled6 AS UnitPriceScaled6,
                   r.tax_rate_scaled6 AS TaxRateScaled6,
                   r.effective_from AS EffectiveFrom,
                   r.effective_to AS EffectiveTo,
                   r.price_remark AS PriceRemark,
                   r.supplier_agreed AS SupplierAgreed,
                   r.agreed_at AS AgreedAt,
                   r.confirm_remark AS ConfirmRemark,
                   r.is_voided AS IsVoided
            FROM material_price_rules r
            INNER JOIN suppliers s ON s.id = r.supplier_id
            INNER JOIN materials m ON m.id = r.material_id
            {where}
            ORDER BY s.canonical_name ASC, m.spec_code ASC, r.effective_from DESC;
            """;

        IEnumerable<PriceRuleViewRow> rows = await conn.QueryAsync<PriceRuleViewRow>(
            new CommandDefinition(sql, parameters, cancellationToken: ct));

        return rows.Select(r => new MaterialPriceRuleView(
            r.RuleId,
            r.SourceSeqNo,
            r.IssueDate,
            r.SupplierId,
            r.SupplierName,
            r.MaterialId,
            r.SpecCode,
            r.RawSpecText,
            r.MaterialName,
            SqliteEnumMapper.ToPricingMode(r.PricingMode),
            FinanceMath.FromScaled6(r.DrawingWeightScaled6),
            FinanceMath.FromScaled6Nullable(r.UnitPriceScaled6),
            FinanceMath.FromScaled6(r.TaxRateScaled6),
            SqliteEnumMapper.FromDbDate(r.EffectiveFrom),
            SqliteEnumMapper.FromDbDate(r.EffectiveTo),
            r.PriceRemark,
            r.SupplierAgreed,
            r.AgreedAt,
            r.ConfirmRemark,
            r.IsVoided != 0)).ToList();
    }

    public async Task<MaterialPriceRuleView?> GetPriceRuleViewByIdAsync(long ruleId, CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        const string sql = """
            SELECT r.id AS RuleId,
                   r.source_seq_no AS SourceSeqNo,
                   r.issue_date AS IssueDate,
                   r.supplier_id AS SupplierId,
                   s.canonical_name AS SupplierName,
                   r.material_id AS MaterialId,
                   m.spec_code AS SpecCode,
                   r.raw_spec_text AS RawSpecText,
                   m.material_name AS MaterialName,
                   r.pricing_mode AS PricingMode,
                   r.drawing_weight_scaled6 AS DrawingWeightScaled6,
                   r.unit_price_scaled6 AS UnitPriceScaled6,
                   r.tax_rate_scaled6 AS TaxRateScaled6,
                   r.effective_from AS EffectiveFrom,
                   r.effective_to AS EffectiveTo,
                   r.price_remark AS PriceRemark,
                   r.supplier_agreed AS SupplierAgreed,
                   r.agreed_at AS AgreedAt,
                   r.confirm_remark AS ConfirmRemark,
                   r.is_voided AS IsVoided
            FROM material_price_rules r
            INNER JOIN suppliers s ON s.id = r.supplier_id
            INNER JOIN materials m ON m.id = r.material_id
            WHERE r.id = @RuleId;
            """;

        PriceRuleViewRow? r = await session.Connection.QuerySingleOrDefaultAsync<PriceRuleViewRow>(
            new CommandDefinition(sql, new { RuleId = ruleId }, transaction: session.Transaction, cancellationToken: ct));

        return r is null ? null : MapPriceRuleView(r);
    }

    public async Task<IReadOnlyList<MaterialPriceRuleView>> QueryPriceRuleViewsBySupplierAndMaterialAsync(
        long supplierId,
        long materialId,
        bool includeVoided = false,
        CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        string voidedClause = includeVoided ? string.Empty : "AND r.is_voided = 0";
        string sql = $"""
            SELECT r.id AS RuleId,
                   r.source_seq_no AS SourceSeqNo,
                   r.issue_date AS IssueDate,
                   r.supplier_id AS SupplierId,
                   s.canonical_name AS SupplierName,
                   r.material_id AS MaterialId,
                   m.spec_code AS SpecCode,
                   r.raw_spec_text AS RawSpecText,
                   m.material_name AS MaterialName,
                   r.pricing_mode AS PricingMode,
                   r.drawing_weight_scaled6 AS DrawingWeightScaled6,
                   r.unit_price_scaled6 AS UnitPriceScaled6,
                   r.tax_rate_scaled6 AS TaxRateScaled6,
                   r.effective_from AS EffectiveFrom,
                   r.effective_to AS EffectiveTo,
                   r.price_remark AS PriceRemark,
                   r.supplier_agreed AS SupplierAgreed,
                   r.agreed_at AS AgreedAt,
                   r.confirm_remark AS ConfirmRemark,
                   r.is_voided AS IsVoided
            FROM material_price_rules r
            INNER JOIN suppliers s ON s.id = r.supplier_id
            INNER JOIN materials m ON m.id = r.material_id
            WHERE r.supplier_id = @SupplierId AND r.material_id = @MaterialId {voidedClause}
            ORDER BY r.effective_from ASC, r.effective_to ASC, r.id ASC;
            """;

        IEnumerable<PriceRuleViewRow> rows = await session.Connection.QueryAsync<PriceRuleViewRow>(
            new CommandDefinition(sql, new { SupplierId = supplierId, MaterialId = materialId }, transaction: session.Transaction, cancellationToken: ct));

        return rows.Select(MapPriceRuleView).ToList();
    }

    public async Task<int> InvalidateCalculationsByPriceRuleAsync(long priceRuleId, CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? conn.BeginTransaction(deferred: false);
        try
        {
            string now = SqliteEnumMapper.NowIso();
            var itemIds = (await conn.QueryAsync<long>(
                new CommandDefinition(
                    """
                    SELECT pc.purchase_item_id
                    FROM purchase_calculations pc
                    INNER JOIN purchase_items pi ON pi.id = pc.purchase_item_id
                    WHERE pc.price_rule_id = @RuleId AND pi.is_locked = 0;
                    """,
                    new { RuleId = priceRuleId },
                    transaction: tx,
                    cancellationToken: ct))).ToList();

            if (itemIds.Count == 0)
            {
                if (ownsTx) await tx.CommitAsync(ct);
                return 0;
            }

            foreach (long[] chunk in itemIds.Chunk(500))
            {
                await conn.ExecuteAsync(
                    new CommandDefinition(
                        "DELETE FROM purchase_calculations WHERE purchase_item_id IN @Ids;",
                        new { Ids = chunk },
                        transaction: tx,
                        cancellationToken: ct));
                await conn.ExecuteAsync(
                    new CommandDefinition(
                        "UPDATE purchase_items SET calc_status = 'PENDING', updated_at = @Now WHERE id IN @Ids AND is_locked = 0;",
                        new { Ids = chunk, Now = now },
                        transaction: tx,
                        cancellationToken: ct));
            }

            if (ownsTx) await tx.CommitAsync(ct);
            return itemIds.Count;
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

    private static MaterialPriceRuleView MapPriceRuleView(PriceRuleViewRow r) => new(
        r.RuleId,
        r.SourceSeqNo,
        r.IssueDate,
        r.SupplierId,
        r.SupplierName,
        r.MaterialId,
        r.SpecCode,
        r.RawSpecText,
        r.MaterialName,
        SqliteEnumMapper.ToPricingMode(r.PricingMode),
        FinanceMath.FromScaled6(r.DrawingWeightScaled6),
        FinanceMath.FromScaled6Nullable(r.UnitPriceScaled6),
        FinanceMath.FromScaled6(r.TaxRateScaled6),
        SqliteEnumMapper.FromDbDate(r.EffectiveFrom),
        SqliteEnumMapper.FromDbDate(r.EffectiveTo),
        r.PriceRemark,
        r.SupplierAgreed,
        r.AgreedAt,
        r.ConfirmRemark,
        r.IsVoided != 0);

    private static string EscapeLikePattern(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    public async Task<IReadOnlyList<MaterialPriceRuleView>> QueryPriceRuleViewsByMaterialAsync(
        long materialId,
        bool includeVoided = true,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        string voidedClause = includeVoided ? string.Empty : "AND r.is_voided = 0";
        string sql = $"""
            SELECT r.id AS RuleId,
                   r.source_seq_no AS SourceSeqNo,
                   r.issue_date AS IssueDate,
                   r.supplier_id AS SupplierId,
                   s.canonical_name AS SupplierName,
                   r.material_id AS MaterialId,
                   m.spec_code AS SpecCode,
                   r.raw_spec_text AS RawSpecText,
                   m.material_name AS MaterialName,
                   r.pricing_mode AS PricingMode,
                   r.drawing_weight_scaled6 AS DrawingWeightScaled6,
                   r.unit_price_scaled6 AS UnitPriceScaled6,
                   r.tax_rate_scaled6 AS TaxRateScaled6,
                   r.effective_from AS EffectiveFrom,
                   r.effective_to AS EffectiveTo,
                   r.price_remark AS PriceRemark,
                   r.supplier_agreed AS SupplierAgreed,
                   r.agreed_at AS AgreedAt,
                   r.confirm_remark AS ConfirmRemark,
                   r.is_voided AS IsVoided
            FROM material_price_rules r
            INNER JOIN suppliers s ON s.id = r.supplier_id
            INNER JOIN materials m ON m.id = r.material_id
            WHERE r.material_id = @MaterialId {voidedClause}
            ORDER BY s.canonical_name ASC, r.effective_from ASC, r.effective_to ASC, r.id ASC;
            """;

        IEnumerable<PriceRuleViewRow> rows = await conn.QueryAsync<PriceRuleViewRow>(
            new CommandDefinition(sql, new { MaterialId = materialId }, cancellationToken: ct));

        return rows.Select(r => new MaterialPriceRuleView(
            r.RuleId,
            r.SourceSeqNo,
            r.IssueDate,
            r.SupplierId,
            r.SupplierName,
            r.MaterialId,
            r.SpecCode,
            r.RawSpecText,
            r.MaterialName,
            SqliteEnumMapper.ToPricingMode(r.PricingMode),
            FinanceMath.FromScaled6(r.DrawingWeightScaled6),
            FinanceMath.FromScaled6Nullable(r.UnitPriceScaled6),
            FinanceMath.FromScaled6(r.TaxRateScaled6),
            SqliteEnumMapper.FromDbDate(r.EffectiveFrom),
            SqliteEnumMapper.FromDbDate(r.EffectiveTo),
            r.PriceRemark,
            r.SupplierAgreed,
            r.AgreedAt,
            r.ConfirmRemark,
            r.IsVoided != 0)).ToList();
    }

    public async Task<IReadOnlyList<MaterialCatalogItem>> ListMaterialCatalogAsync(CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        IEnumerable<MaterialCatalogRow> rows = await conn.QueryAsync<MaterialCatalogRow>(
            new CommandDefinition(
                """
                SELECT m.id AS MaterialId,
                       m.spec_code AS SpecCode,
                       m.material_name AS MaterialName,
                       m.unit AS Unit,
                       COUNT(CASE WHEN r.is_voided = 0 THEN 1 END) AS ActiveRuleCount,
                       COUNT(DISTINCT CASE WHEN r.is_voided = 0 THEN r.supplier_id END) AS SupplierCount
                FROM materials m
                LEFT JOIN material_price_rules r ON r.material_id = m.id
                GROUP BY m.id, m.spec_code, m.material_name, m.unit
                ORDER BY m.spec_code ASC, m.material_name ASC;
                """,
                cancellationToken: ct));

        return rows.Select(r => new MaterialCatalogItem(
            r.MaterialId,
            r.SpecCode,
            r.MaterialName,
            r.Unit,
            r.ActiveRuleCount,
            r.SupplierCount)).ToList();
    }

    public async Task<MaterialCatalogItem?> GetMaterialCatalogItemAsync(long materialId, CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        MaterialCatalogRow? row = await conn.QuerySingleOrDefaultAsync<MaterialCatalogRow>(
            new CommandDefinition(
                """
                SELECT m.id AS MaterialId,
                       m.spec_code AS SpecCode,
                       m.material_name AS MaterialName,
                       m.unit AS Unit,
                       COUNT(CASE WHEN r.is_voided = 0 THEN 1 END) AS ActiveRuleCount,
                       COUNT(DISTINCT CASE WHEN r.is_voided = 0 THEN r.supplier_id END) AS SupplierCount
                FROM materials m
                LEFT JOIN material_price_rules r ON r.material_id = m.id
                WHERE m.id = @MaterialId
                GROUP BY m.id, m.spec_code, m.material_name, m.unit;
                """,
                new { MaterialId = materialId },
                cancellationToken: ct));

        return row is null
            ? null
            : new MaterialCatalogItem(
                row.MaterialId,
                row.SpecCode,
                row.MaterialName,
                row.Unit,
                row.ActiveRuleCount,
                row.SupplierCount);
    }

    private sealed class MaterialCatalogRow
    {
        public long MaterialId { get; set; }
        public string SpecCode { get; set; } = string.Empty;
        public string MaterialName { get; set; } = string.Empty;
        public string Unit { get; set; } = "件";
        public int ActiveRuleCount { get; set; }
        public int SupplierCount { get; set; }
    }

    private sealed class PriceRuleViewRow
    {
        public long RuleId { get; set; }
        public string? SourceSeqNo { get; set; }
        public string? IssueDate { get; set; }
        public long SupplierId { get; set; }
        public string SupplierName { get; set; } = string.Empty;
        public long MaterialId { get; set; }
        public string SpecCode { get; set; } = string.Empty;
        public string RawSpecText { get; set; } = string.Empty;
        public string MaterialName { get; set; } = string.Empty;
        public string PricingMode { get; set; } = "WEIGHT_CAPPED_KG";
        public long DrawingWeightScaled6 { get; set; }
        public long? UnitPriceScaled6 { get; set; }
        public long TaxRateScaled6 { get; set; }
        public string EffectiveFrom { get; set; } = string.Empty;
        public string EffectiveTo { get; set; } = string.Empty;
        public string? PriceRemark { get; set; }
        public string? SupplierAgreed { get; set; }
        public string? AgreedAt { get; set; }
        public string? ConfirmRemark { get; set; }
        public int IsVoided { get; set; }
    }

    private sealed class PriceRuleRow
    {
        public long Id { get; set; }
        public string? SourceSeqNo { get; set; }
        public string? IssueDate { get; set; }
        public long SupplierId { get; set; }
        public long MaterialId { get; set; }
        public string RawSpecText { get; set; } = string.Empty;
        public string PricingMode { get; set; } = "WEIGHT_CAPPED_KG";
        public long DrawingWeightScaled6 { get; set; }
        public long? UnitPriceScaled6 { get; set; }
        public long TaxRateScaled6 { get; set; }
        public string EffectiveFrom { get; set; } = string.Empty;
        public string EffectiveTo { get; set; } = string.Empty;
        public string? PriceRemark { get; set; }
        public string? SupplierAgreed { get; set; }
        public string? AgreedAt { get; set; }
        public string? ConfirmRemark { get; set; }
        public int IsVoided { get; set; }
        public long? ImportBatchId { get; set; }
        public string CreatedAt { get; set; } = string.Empty;

        public MaterialPriceRule ToEntity() => new()
        {
            Id = Id,
            SourceSeqNo = SourceSeqNo,
            IssueDate = IssueDate,
            SupplierId = SupplierId,
            MaterialId = MaterialId,
            RawSpecText = RawSpecText,
            PricingMode = SqliteEnumMapper.ToPricingMode(PricingMode),
            DrawingWeight = FinanceMath.FromScaled6(DrawingWeightScaled6),
            UnitPrice = FinanceMath.FromScaled6Nullable(UnitPriceScaled6),
            TaxRate = FinanceMath.FromScaled6(TaxRateScaled6),
            EffectiveFrom = SqliteEnumMapper.FromDbDate(EffectiveFrom),
            EffectiveTo = SqliteEnumMapper.FromDbDate(EffectiveTo),
            PriceRemark = PriceRemark,
            SupplierAgreed = SupplierAgreed,
            AgreedAt = AgreedAt,
            ConfirmRemark = ConfirmRemark,
            IsVoided = IsVoided != 0,
            ImportBatchId = ImportBatchId,
            CreatedAt = CreatedAt
        };
    }
}
