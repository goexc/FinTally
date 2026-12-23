using Dapper;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;
using Microsoft.Data.Sqlite;

namespace FinTally.Infrastructure.Persistence.Repositories;

public sealed class ReconciliationRepository : IReconciliationRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public ReconciliationRepository(ISqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<long> SaveSessionAsync(
        ReconciliationSession session,
        IReadOnlyList<ReconciliationItem> items,
        CancellationToken ct = default)
    {
        await using SqliteDbSession dbSession = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = dbSession.Connection;
        bool ownsTx = dbSession.Transaction is null;
        SqliteTransaction tx = dbSession.Transaction ?? conn.BeginTransaction(deferred: false);
        try
        {

        string createdAt = string.IsNullOrEmpty(session.CreatedAt) ? SqliteEnumMapper.NowIso() : session.CreatedAt;

        long sessionId = await conn.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                INSERT INTO reconciliation_sessions (
                    session_no, supplier_id, date_from, date_to, supplier_file_name, supplier_file_sha256,
                    tolerance_amount_scaled4, internal_count, supplier_count, matched_count,
                    tolerance_matched_count, discrepancy_count, internal_gross_total_scaled4,
                    supplier_gross_total_scaled4, diff_gross_total_scaled4, status, created_at
                ) VALUES (
                    @SessionNo, @SupplierId, @DateFrom, @DateTo, @FileName, @FileSha256,
                    @Tol, @IntCnt, @SupCnt, @MatchedCnt,
                    @TolCnt, @DiffCnt, @IntGross,
                    @SupGross, @DiffGross, @Status, @CreatedAt
                )
                RETURNING id;
                """,
                new
                {
                    session.SessionNo,
                    session.SupplierId,
                    DateFrom = SqliteEnumMapper.ToDbDate(session.DateFrom),
                    DateTo = SqliteEnumMapper.ToDbDate(session.DateTo),
                    FileName = session.SupplierFileName,
                    FileSha256 = session.SupplierFileSha256,
                    Tol = FinanceMath.ToScaled4(session.ToleranceAmount),
                    IntCnt = session.InternalCount,
                    SupCnt = session.SupplierCount,
                    MatchedCnt = session.MatchedCount,
                    TolCnt = session.ToleranceMatchedCount,
                    DiffCnt = session.DiscrepancyCount,
                    IntGross = FinanceMath.ToScaled4(session.InternalGrossTotal),
                    SupGross = FinanceMath.ToScaled4(session.SupplierGrossTotal),
                    DiffGross = FinanceMath.ToScaled4(session.DiffGrossTotal),
                    Status = SqliteEnumMapper.ToDb(session.Status),
                    CreatedAt = createdAt
                },
                transaction: tx,
                cancellationToken: ct));

        session.Id = sessionId;
        session.CreatedAt = createdAt;

        await using SqliteCommand insertItemCmd = conn.CreateCommand();
        insertItemCmd.Transaction = tx;
        insertItemCmd.CommandText = """
            INSERT INTO reconciliation_items (
                session_id, match_type, match_status, purchase_item_id, supplier_row_no,
                business_key, doc_no, ref_doc_no, material_name, spec,
                internal_qty_scaled6, supplier_qty_scaled6, internal_weight_scaled6, supplier_weight_scaled6,
                internal_gross_scaled4, supplier_gross_scaled4, diff_gross_scaled4,
                diff_summary, detail_json, resolution_note
            ) VALUES (
                @sid, @mType, @mStatus, @pItemId, @supRow,
                @bKey, @docNo, @refDocNo, @matName, @spec,
                @iQty, @sQty, @iWeight, @sWeight,
                @iGross, @sGross, @dGross,
                @summary, @detail, @note
            );
            """;

        SqliteParameter pSid = insertItemCmd.Parameters.Add("@sid", SqliteType.Integer);
        SqliteParameter pMType = insertItemCmd.Parameters.Add("@mType", SqliteType.Text);
        SqliteParameter pMStatus = insertItemCmd.Parameters.Add("@mStatus", SqliteType.Text);
        SqliteParameter pPItemId = insertItemCmd.Parameters.Add("@pItemId", SqliteType.Integer);
        SqliteParameter pSupRow = insertItemCmd.Parameters.Add("@supRow", SqliteType.Integer);
        SqliteParameter pBKey = insertItemCmd.Parameters.Add("@bKey", SqliteType.Text);
        SqliteParameter pDocNo = insertItemCmd.Parameters.Add("@docNo", SqliteType.Text);
        SqliteParameter pRefDocNo = insertItemCmd.Parameters.Add("@refDocNo", SqliteType.Text);
        SqliteParameter pMatName = insertItemCmd.Parameters.Add("@matName", SqliteType.Text);
        SqliteParameter pSpec = insertItemCmd.Parameters.Add("@spec", SqliteType.Text);
        SqliteParameter pIQty = insertItemCmd.Parameters.Add("@iQty", SqliteType.Integer);
        SqliteParameter pSQty = insertItemCmd.Parameters.Add("@sQty", SqliteType.Integer);
        SqliteParameter pIWeight = insertItemCmd.Parameters.Add("@iWeight", SqliteType.Integer);
        SqliteParameter pSWeight = insertItemCmd.Parameters.Add("@sWeight", SqliteType.Integer);
        SqliteParameter pIGross = insertItemCmd.Parameters.Add("@iGross", SqliteType.Integer);
        SqliteParameter pSGross = insertItemCmd.Parameters.Add("@sGross", SqliteType.Integer);
        SqliteParameter pDGross = insertItemCmd.Parameters.Add("@dGross", SqliteType.Integer);
        SqliteParameter pSummary = insertItemCmd.Parameters.Add("@summary", SqliteType.Text);
        SqliteParameter pDetail = insertItemCmd.Parameters.Add("@detail", SqliteType.Text);
        SqliteParameter pNote = insertItemCmd.Parameters.Add("@note", SqliteType.Text);

        foreach (ReconciliationItem item in items)
        {
            ct.ThrowIfCancellationRequested();

            pSid.Value = sessionId;
            pMType.Value = SqliteEnumMapper.ToDb(item.MatchType);
            pMStatus.Value = SqliteEnumMapper.ToDb(item.MatchStatus);
            pPItemId.Value = item.PurchaseItemId.HasValue ? item.PurchaseItemId.Value : DBNull.Value;
            pSupRow.Value = item.SupplierRowNo.HasValue ? item.SupplierRowNo.Value : DBNull.Value;
            pBKey.Value = (object?)item.BusinessKey ?? DBNull.Value;
            pDocNo.Value = (object?)item.DocNo ?? DBNull.Value;
            pRefDocNo.Value = (object?)item.RefDocNo ?? DBNull.Value;
            pMatName.Value = (object?)item.MaterialName ?? DBNull.Value;
            pSpec.Value = (object?)item.Spec ?? DBNull.Value;
            pIQty.Value = item.InternalQty.HasValue ? FinanceMath.ToScaled6(item.InternalQty.Value) : DBNull.Value;
            pSQty.Value = item.SupplierQty.HasValue ? FinanceMath.ToScaled6(item.SupplierQty.Value) : DBNull.Value;
            pIWeight.Value = item.InternalWeight.HasValue ? FinanceMath.ToScaled6(item.InternalWeight.Value) : DBNull.Value;
            pSWeight.Value = item.SupplierWeight.HasValue ? FinanceMath.ToScaled6(item.SupplierWeight.Value) : DBNull.Value;
            pIGross.Value = item.InternalGross.HasValue ? FinanceMath.ToScaled4(item.InternalGross.Value) : DBNull.Value;
            pSGross.Value = item.SupplierGross.HasValue ? FinanceMath.ToScaled4(item.SupplierGross.Value) : DBNull.Value;
            pDGross.Value = item.DiffGross.HasValue ? FinanceMath.ToScaled4(item.DiffGross.Value) : DBNull.Value;
            pSummary.Value = (object?)item.DiffSummary ?? DBNull.Value;
            pDetail.Value = (object?)item.DetailJson ?? DBNull.Value;
            pNote.Value = (object?)item.ResolutionNote ?? DBNull.Value;

            await insertItemCmd.ExecuteNonQueryAsync(ct);
        }

        if (ownsTx) await tx.CommitAsync(ct);
        return sessionId;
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

    public async Task<(int LockedItems, int InvoicesWrittenBack)> ConfirmAndLockSessionAsync(
        long sessionId,
        IReadOnlyList<(long PurchaseItemId, ReconcileStatus Status, bool ShouldLock)> itemUpdates,
        IReadOnlyDictionary<string, string> docNoToInvoiceNo,
        CancellationToken ct = default,
        long? expectedSupplierId = null)
    {
        await using SqliteDbSession dbSession = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = dbSession.Connection;
        bool ownsTx = dbSession.Transaction is null;
        SqliteTransaction tx = dbSession.Transaction ?? conn.BeginTransaction(deferred: false);
        try
        {
            string now = SqliteEnumMapper.NowIso();

            int sessionRows = await conn.ExecuteAsync(
                new CommandDefinition(
                    "UPDATE reconciliation_sessions SET status = 'CONFIRMED' WHERE id = @SessionId AND status = 'DRAFT';",
                    new { SessionId = sessionId },
                    transaction: tx,
                    cancellationToken: ct));

            if (sessionRows == 0)
            {
                throw new InvalidOperationException("该对账会话不存在或已处于确认核销状态，禁止重复锁定。");
            }

            await using SqliteCommand itemCmd = conn.CreateCommand();
            itemCmd.Transaction = tx;
            itemCmd.CommandText = """
                UPDATE purchase_items
                SET reconcile_status = @status,
                    is_locked = CASE WHEN @lockFlag = 1 THEN 1 ELSE is_locked END,
                    updated_at = @updatedAt
                WHERE id = @itemId AND is_locked = 0;
                """;
            SqliteParameter pStatus = itemCmd.Parameters.Add("@status", SqliteType.Text);
            SqliteParameter pLock = itemCmd.Parameters.Add("@lockFlag", SqliteType.Integer);
            SqliteParameter pUpdatedAt = itemCmd.Parameters.Add("@updatedAt", SqliteType.Text);
            SqliteParameter pItemId = itemCmd.Parameters.Add("@itemId", SqliteType.Integer);

            int lockedCount = 0;
            foreach ((long itemId, ReconcileStatus status, bool shouldLock) in itemUpdates)
            {
                pStatus.Value = SqliteEnumMapper.ToDb(status);
                pLock.Value = shouldLock ? 1 : 0;
                pUpdatedAt.Value = now;
                pItemId.Value = itemId;

                int rows = await itemCmd.ExecuteNonQueryAsync(ct);
                if (rows > 0 && shouldLock)
                {
                    lockedCount++;
                }
            }

            // 回写供应商标准采购开单表头的发票号（限定目标供应商且仅补全为空的发票号）
            int invoicesWritten = 0;
            foreach (KeyValuePair<string, string> kv in docNoToInvoiceNo)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                {
                    continue;
                }

                string supplierClause = expectedSupplierId.HasValue ? " AND supplier_id = @SupplierId" : string.Empty;
                int affected = await conn.ExecuteAsync(
                    new CommandDefinition(
                        $"""
                        UPDATE purchase_vouchers
                        SET invoice_no = @InvoiceNo, updated_at = @UpdatedAt
                        WHERE doc_no = @DocNo AND (invoice_no IS NULL OR invoice_no = ''){supplierClause};
                        """,
                        new
                        {
                            DocNo = TextNormalizer.NormalizeKeySegment(kv.Key),
                            InvoiceNo = TextNormalizer.NormalizeDisplay(kv.Value),
                            UpdatedAt = now,
                            SupplierId = expectedSupplierId ?? 0
                        },
                        transaction: tx,
                        cancellationToken: ct));
                invoicesWritten += affected;
            }

            if (ownsTx) await tx.CommitAsync(ct);
            return (lockedCount, invoicesWritten);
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

    public async Task<int> UnconfirmAndUnlockSessionAsync(long sessionId, CancellationToken ct = default)
    {
        await using SqliteDbSession dbSession = await _connectionFactory.AcquireSessionAsync(ct);
        SqliteConnection conn = dbSession.Connection;
        bool ownsTx = dbSession.Transaction is null;
        SqliteTransaction tx = dbSession.Transaction ?? conn.BeginTransaction(deferred: false);
        try
        {
            string now = SqliteEnumMapper.NowIso();

            int sessionRows = await conn.ExecuteAsync(
                new CommandDefinition(
                    "UPDATE reconciliation_sessions SET status = 'DRAFT' WHERE id = @SessionId AND status = 'CONFIRMED';",
                    new { SessionId = sessionId },
                    transaction: tx,
                    cancellationToken: ct));

            if (sessionRows == 0)
            {
                if (ownsTx) await tx.CommitAsync(ct);
                return 0;
            }

            // 仅解锁本会话内匹配通过且未被其他仍处于 CONFIRMED 状态会话锁定的明细行
            int unlocked = await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    UPDATE purchase_items
                    SET is_locked = 0,
                        reconcile_status = 'UNRECONCILED',
                        updated_at = @Now
                    WHERE is_locked = 1
                      AND id IN (
                          SELECT DISTINCT ri.purchase_item_id
                          FROM reconciliation_items ri
                          WHERE ri.session_id = @SessionId
                            AND ri.purchase_item_id IS NOT NULL
                            AND ri.match_status IN ('MATCHED', 'MATCHED_TOLERANCE')
                      )
                      AND NOT EXISTS (
                          SELECT 1
                          FROM reconciliation_items ri2
                          INNER JOIN reconciliation_sessions rs2 ON rs2.id = ri2.session_id
                          WHERE ri2.purchase_item_id = purchase_items.id
                            AND rs2.status = 'CONFIRMED'
                            AND rs2.id != @SessionId
                            AND ri2.match_status IN ('MATCHED', 'MATCHED_TOLERANCE')
                      );
                    """,
                    new { SessionId = sessionId, Now = now },
                    transaction: tx,
                    cancellationToken: ct));

            if (ownsTx) await tx.CommitAsync(ct);
            return unlocked;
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

    public async Task<IReadOnlyList<ReconciliationItemHistoryView>> GetSessionItemsAsync(
        long sessionId,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        IEnumerable<HistoryItemRow> rows = await conn.QueryAsync<HistoryItemRow>(
            new CommandDefinition(
                """
                SELECT id AS ItemId,
                       session_id AS SessionId,
                       match_type AS MatchType,
                       match_status AS MatchStatus,
                       purchase_item_id AS PurchaseItemId,
                       supplier_row_no AS SupplierRowNo,
                       COALESCE(doc_no, '') AS DocNo,
                       COALESCE(ref_doc_no, '') AS RefDocNo,
                       COALESCE(material_name, '') AS MaterialName,
                       COALESCE(spec, '') AS Spec,
                       internal_qty_scaled6 AS InternalQtyScaled6,
                       supplier_qty_scaled6 AS SupplierQtyScaled6,
                       internal_weight_scaled6 AS InternalWeightScaled6,
                       supplier_weight_scaled6 AS SupplierWeightScaled6,
                       internal_gross_scaled4 AS InternalGrossScaled4,
                       supplier_gross_scaled4 AS SupplierGrossScaled4,
                       diff_gross_scaled4 AS DiffGrossScaled4,
                       COALESCE(diff_summary, '') AS DiffSummary,
                       resolution_note AS ResolutionNote
                FROM reconciliation_items
                WHERE session_id = @SessionId
                ORDER BY id ASC;
                """,
                new { SessionId = sessionId },
                cancellationToken: ct));

        return rows.Select(r => new ReconciliationItemHistoryView(
            r.ItemId,
            r.SessionId,
            SqliteEnumMapper.ToReconcileMatchType(r.MatchType),
            SqliteEnumMapper.ToReconcileMatchStatus(r.MatchStatus),
            r.PurchaseItemId,
            r.SupplierRowNo,
            r.DocNo,
            r.RefDocNo,
            r.MaterialName,
            r.Spec,
            FinanceMath.FromScaled6Nullable(r.InternalQtyScaled6),
            FinanceMath.FromScaled6Nullable(r.SupplierQtyScaled6),
            FinanceMath.FromScaled6Nullable(r.InternalWeightScaled6),
            FinanceMath.FromScaled6Nullable(r.SupplierWeightScaled6),
            FinanceMath.FromScaled4Nullable(r.InternalGrossScaled4),
            FinanceMath.FromScaled4Nullable(r.SupplierGrossScaled4),
            FinanceMath.FromScaled4Nullable(r.DiffGrossScaled4),
            r.DiffSummary,
            r.ResolutionNote)).ToList();
    }

    public async Task<bool> UpdateResolutionNoteAsync(
        long reconciliationItemId,
        string? note,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        int rows = await conn.ExecuteAsync(
            new CommandDefinition(
                "UPDATE reconciliation_items SET resolution_note = @Note WHERE id = @Id;",
                new { Id = reconciliationItemId, Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim() },
                cancellationToken: ct));
        return rows > 0;
    }

    private sealed class HistoryItemRow
    {
        public long ItemId { get; set; }
        public long SessionId { get; set; }
        public string MatchType { get; set; } = "UNMATCHED";
        public string MatchStatus { get; set; } = "MATCHED";
        public long? PurchaseItemId { get; set; }
        public int? SupplierRowNo { get; set; }
        public string DocNo { get; set; } = string.Empty;
        public string RefDocNo { get; set; } = string.Empty;
        public string MaterialName { get; set; } = string.Empty;
        public string Spec { get; set; } = string.Empty;
        public long? InternalQtyScaled6 { get; set; }
        public long? SupplierQtyScaled6 { get; set; }
        public long? InternalWeightScaled6 { get; set; }
        public long? SupplierWeightScaled6 { get; set; }
        public long? InternalGrossScaled4 { get; set; }
        public long? SupplierGrossScaled4 { get; set; }
        public long? DiffGrossScaled4 { get; set; }
        public string DiffSummary { get; set; } = string.Empty;
        public string? ResolutionNote { get; set; }
    }

    public async Task<IReadOnlyList<ReconciliationSessionSummaryView>> GetRecentSessionsAsync(
        int limit = 50,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);

        IEnumerable<SessionRow> rows = await conn.QueryAsync<SessionRow>(
            new CommandDefinition(
                """
                SELECT rs.id AS SessionId,
                       rs.session_no AS SessionNo,
                       rs.supplier_id AS SupplierId,
                       s.canonical_name AS SupplierName,
                       rs.date_from AS DateFrom,
                       rs.date_to AS DateTo,
                       rs.supplier_file_name AS SupplierFileName,
                       rs.tolerance_amount_scaled4 AS ToleranceScaled4,
                       rs.internal_count AS InternalCount,
                       rs.supplier_count AS SupplierCount,
                       rs.matched_count AS MatchedCount,
                       rs.tolerance_matched_count AS ToleranceMatchedCount,
                       rs.discrepancy_count AS DiscrepancyCount,
                       rs.internal_gross_total_scaled4 AS InternalGrossScaled4,
                       rs.supplier_gross_total_scaled4 AS SupplierGrossScaled4,
                       rs.diff_gross_total_scaled4 AS DiffGrossScaled4,
                       rs.status AS Status,
                       rs.created_at AS CreatedAt
                FROM reconciliation_sessions rs
                INNER JOIN suppliers s ON s.id = rs.supplier_id
                ORDER BY rs.id DESC
                LIMIT @Limit;
                """,
                new { Limit = limit },
                cancellationToken: ct));

        return rows.Select(r => new ReconciliationSessionSummaryView(
            r.SessionId,
            r.SessionNo,
            r.SupplierId,
            r.SupplierName,
            SqliteEnumMapper.FromDbDate(r.DateFrom),
            SqliteEnumMapper.FromDbDate(r.DateTo),
            r.SupplierFileName,
            FinanceMath.FromScaled4(r.ToleranceScaled4),
            r.InternalCount,
            r.SupplierCount,
            r.MatchedCount,
            r.ToleranceMatchedCount,
            r.DiscrepancyCount,
            FinanceMath.FromScaled4(r.InternalGrossScaled4),
            FinanceMath.FromScaled4(r.SupplierGrossScaled4),
            FinanceMath.FromScaled4(r.DiffGrossScaled4),
            SqliteEnumMapper.ToReconciliationSessionStatus(r.Status),
            r.CreatedAt)).ToList();
    }

    private sealed class SessionRow
    {
        public long SessionId { get; set; }
        public string SessionNo { get; set; } = string.Empty;
        public long SupplierId { get; set; }
        public string SupplierName { get; set; } = string.Empty;
        public string DateFrom { get; set; } = string.Empty;
        public string DateTo { get; set; } = string.Empty;
        public string SupplierFileName { get; set; } = string.Empty;
        public long ToleranceScaled4 { get; set; }
        public int InternalCount { get; set; }
        public int SupplierCount { get; set; }
        public int MatchedCount { get; set; }
        public int ToleranceMatchedCount { get; set; }
        public int DiscrepancyCount { get; set; }
        public long InternalGrossScaled4 { get; set; }
        public long SupplierGrossScaled4 { get; set; }
        public long DiffGrossScaled4 { get; set; }
        public string Status { get; set; } = "DRAFT";
        public string CreatedAt { get; set; } = string.Empty;
    }
}
