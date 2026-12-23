using Dapper;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Entities;
using FinTally.Domain.ValueObjects;
using Microsoft.Data.Sqlite;

namespace FinTally.Infrastructure.Persistence.Repositories;

public sealed class SupplierRepository : ISupplierRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public SupplierRepository(ISqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<Supplier?> FindByNameOrAliasAsync(string nameOrAlias, CancellationToken ct = default)
    {
        string normalized = TextNormalizer.NormalizeSupplierName(nameOrAlias);
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);

        SupplierRow? row = await session.Connection.QuerySingleOrDefaultAsync<SupplierRow>(
            new CommandDefinition(
                """
                SELECT s.id AS Id, s.supplier_code AS SupplierCode, s.canonical_name AS CanonicalName,
                       s.is_active AS IsActive, s.created_at AS CreatedAt
                FROM suppliers s
                WHERE s.canonical_name = @Name COLLATE NOCASE
                UNION ALL
                SELECT s.id AS Id, s.supplier_code AS SupplierCode, s.canonical_name AS CanonicalName,
                       s.is_active AS IsActive, s.created_at AS CreatedAt
                FROM supplier_aliases a
                INNER JOIN suppliers s ON s.id = a.supplier_id
                WHERE a.alias_name = @Name COLLATE NOCASE
                LIMIT 1;
                """,
                new { Name = normalized },
                transaction: session.Transaction,
                cancellationToken: ct));

        return row?.ToEntity();
    }

    public async Task<Supplier> GetOrCreateByCanonicalNameAsync(
        string canonicalName,
        string? supplierCode = null,
        CancellationToken ct = default)
    {
        string normalized = TextNormalizer.NormalizeSupplierName(canonicalName);
        if (string.IsNullOrEmpty(normalized))
        {
            throw new ArgumentException("供应商名称不能为空。", nameof(canonicalName));
        }

        Supplier? existing = await FindByNameOrAliasAsync(normalized, ct);
        if (existing is not null)
        {
            return existing;
        }

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        string now = SqliteEnumMapper.NowIso();
        string? normCode = string.IsNullOrWhiteSpace(supplierCode)
            ? null
            : TextNormalizer.NormalizeKeySegment(supplierCode);

        long id = await session.Connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                INSERT INTO suppliers (supplier_code, canonical_name, is_active, created_at)
                VALUES (@SupplierCode, @CanonicalName, 1, @CreatedAt)
                RETURNING id;
                """,
                new { SupplierCode = normCode, CanonicalName = normalized, CreatedAt = now },
                transaction: session.Transaction,
                cancellationToken: ct));

        return new Supplier
        {
            Id = id,
            SupplierCode = normCode,
            CanonicalName = normalized,
            IsActive = true,
            CreatedAt = now
        };
    }

    public async Task AddAliasAsync(long supplierId, string aliasName, CancellationToken ct = default)
    {
        string normalized = TextNormalizer.NormalizeSupplierName(aliasName);
        if (string.IsNullOrEmpty(normalized))
        {
            throw new ArgumentException("供应商别名不能为空。", nameof(aliasName));
        }

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);

        long? canonicalOwner = await session.Connection.ExecuteScalarAsync<long?>(
            new CommandDefinition(
                "SELECT id FROM suppliers WHERE canonical_name = @AliasName COLLATE NOCASE;",
                new { AliasName = normalized },
                transaction: session.Transaction,
                cancellationToken: ct));

        if (canonicalOwner.HasValue)
        {
            if (canonicalOwner.Value == supplierId)
            {
                throw new InvalidOperationException($"「{normalized}」已是该供应商的标准全称，无需重复绑定为简称。");
            }

            throw new InvalidOperationException($"「{normalized}」已是另一供应商（ID={canonicalOwner.Value}）的标准全称，如需归并请使用「合并重复供应商」功能。");
        }

        long? existingOwner = await session.Connection.ExecuteScalarAsync<long?>(
            new CommandDefinition(
                "SELECT supplier_id FROM supplier_aliases WHERE alias_name = @AliasName COLLATE NOCASE;",
                new { AliasName = normalized },
                transaction: session.Transaction,
                cancellationToken: ct));

        if (existingOwner.HasValue)
        {
            if (existingOwner.Value == supplierId)
            {
                return;
            }

            throw new InvalidOperationException($"供应商简称「{normalized}」已绑定到其他供应商（ID={existingOwner.Value}）。");
        }

        await session.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO supplier_aliases (supplier_id, alias_name, created_at)
                VALUES (@SupplierId, @AliasName, @CreatedAt);
                """,
                new { SupplierId = supplierId, AliasName = normalized, CreatedAt = SqliteEnumMapper.NowIso() },
                transaction: session.Transaction,
                cancellationToken: ct));
    }

    public async Task RemoveAliasAsync(long supplierId, string aliasName, CancellationToken ct = default)
    {
        string normalized = TextNormalizer.NormalizeSupplierName(aliasName);
        if (string.IsNullOrEmpty(normalized))
        {
            return;
        }

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        await session.Connection.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM supplier_aliases WHERE supplier_id = @SupplierId AND alias_name = @AliasName COLLATE NOCASE;",
                new { SupplierId = supplierId, AliasName = normalized },
                transaction: session.Transaction,
                cancellationToken: ct));
    }

    public async Task MergeSuppliersAsync(long sourceSupplierId, long targetSupplierId, CancellationToken ct = default)
    {
        if (sourceSupplierId == targetSupplierId)
        {
            throw new ArgumentException("源供应商与目标供应商不能相同。");
        }

        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = session.Connection;
        bool ownsTx = session.Transaction is null;
        SqliteTransaction tx = session.Transaction ?? conn.BeginTransaction(deferred: false);

        try
        {
            string? sourceName = await conn.ExecuteScalarAsync<string?>(
                new CommandDefinition("SELECT canonical_name FROM suppliers WHERE id = @Id;", new { Id = sourceSupplierId }, transaction: tx, cancellationToken: ct));
            string? targetName = await conn.ExecuteScalarAsync<string?>(
                new CommandDefinition("SELECT canonical_name FROM suppliers WHERE id = @Id;", new { Id = targetSupplierId }, transaction: tx, cancellationToken: ct));

            if (string.IsNullOrEmpty(sourceName) || string.IsNullOrEmpty(targetName))
            {
                throw new InvalidOperationException("找不到指定的源供应商或目标供应商。");
            }

            // 迁移价格规则、采购单据、对账会话与别名
            await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    UPDATE material_price_rules SET supplier_id = @TargetId WHERE supplier_id = @SourceId;
                    UPDATE purchase_vouchers SET supplier_id = @TargetId WHERE supplier_id = @SourceId;
                    UPDATE reconciliation_sessions SET supplier_id = @TargetId WHERE supplier_id = @SourceId;
                    UPDATE supplier_aliases SET supplier_id = @TargetId WHERE supplier_id = @SourceId;
                    DELETE FROM suppliers WHERE id = @SourceId;
                    """,
                    new { SourceId = sourceSupplierId, TargetId = targetSupplierId },
                    transaction: tx,
                    cancellationToken: ct));

            // 同步刷新被迁移单据的采购明细内容指纹，防止重导历史文件时因供应商全称变化误报冲突
            var migratedItems = (await conn.QueryAsync<(long Id, string DocDate, string? WarehouseName, string MaterialName, string Spec, string Unit, long QuantityScaled6, long? DeliveryWeightScaled6, string RefDocNo, string? Remark)>(
                new CommandDefinition(
                    """
                    SELECT pi.id, pv.doc_date, pi.warehouse_name, pi.material_name, pi.spec, pi.unit,
                           pi.quantity_scaled6, pi.delivery_weight_scaled6, pi.ref_doc_no, pi.remark
                    FROM purchase_items pi
                    INNER JOIN purchase_vouchers pv ON pv.id = pi.voucher_id
                    WHERE pv.supplier_id = @TargetId AND pi.content_fingerprint IS NOT NULL;
                    """,
                    new { TargetId = targetSupplierId },
                    transaction: tx,
                    cancellationToken: ct))).ToList();

            if (migratedItems.Count > 0)
            {
                await using SqliteCommand fpCmd = conn.CreateCommand();
                fpCmd.Transaction = tx;
                fpCmd.CommandText = "UPDATE purchase_items SET content_fingerprint = @fp WHERE id = @id AND content_fingerprint != @fp;";
                SqliteParameter pFp = fpCmd.Parameters.Add("@fp", SqliteType.Text);
                SqliteParameter pId = fpCmd.Parameters.Add("@id", SqliteType.Integer);
                foreach (var it in migratedItems)
                {
                    pFp.Value = TextNormalizer.BuildPurchaseContentFingerprint(
                        it.DocDate, targetName, it.WarehouseName, it.MaterialName, it.Spec,
                        it.Unit, it.QuantityScaled6, it.DeliveryWeightScaled6, it.RefDocNo, it.Remark);
                    pId.Value = it.Id;
                    await fpCmd.ExecuteNonQueryAsync(ct);
                }
            }

            // 将被合并的源供应商名称自动注册为目标供应商的简称别名（若不与全称冲突）
            if (!string.Equals(sourceName, targetName, StringComparison.OrdinalIgnoreCase))
            {
                await conn.ExecuteAsync(
                    new CommandDefinition(
                        """
                        INSERT OR IGNORE INTO supplier_aliases (supplier_id, alias_name, created_at)
                        VALUES (@TargetId, @AliasName, @Now);
                        """,
                        new { TargetId = targetSupplierId, AliasName = sourceName, Now = SqliteEnumMapper.NowIso() },
                        transaction: tx,
                        cancellationToken: ct));
            }

            if (ownsTx) await tx.CommitAsync(ct);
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

    public async Task<IReadOnlyList<SupplierWithAliases>> GetAllWithAliasesAsync(CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        var suppliers = (await conn.QueryAsync<SupplierRow>(
            new CommandDefinition(
                """
                SELECT id AS Id, supplier_code AS SupplierCode, canonical_name AS CanonicalName,
                       is_active AS IsActive, created_at AS CreatedAt
                FROM suppliers
                ORDER BY canonical_name ASC;
                """,
                cancellationToken: ct))).ToList();

        var aliases = (await conn.QueryAsync<AliasRow>(
            new CommandDefinition(
                """
                SELECT supplier_id AS SupplierId, alias_name AS AliasName
                FROM supplier_aliases
                ORDER BY alias_name ASC;
                """,
                cancellationToken: ct)))
            .GroupBy(a => a.SupplierId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(x => x.AliasName).ToList());

        return suppliers
            .Select(s => new SupplierWithAliases(
                s.Id,
                s.SupplierCode,
                s.CanonicalName,
                s.IsActive != 0,
                aliases.TryGetValue(s.Id, out IReadOnlyList<string>? list) ? list : []))
            .ToList();
    }

    private sealed class SupplierRow
    {
        public long Id { get; set; }
        public string? SupplierCode { get; set; }
        public string CanonicalName { get; set; } = string.Empty;
        public int IsActive { get; set; }
        public string CreatedAt { get; set; } = string.Empty;

        public Supplier ToEntity() => new()
        {
            Id = Id,
            SupplierCode = SupplierCode,
            CanonicalName = CanonicalName,
            IsActive = IsActive != 0,
            CreatedAt = CreatedAt
        };
    }

    private sealed class AliasRow
    {
        public long SupplierId { get; set; }
        public string AliasName { get; set; } = string.Empty;
    }
}
