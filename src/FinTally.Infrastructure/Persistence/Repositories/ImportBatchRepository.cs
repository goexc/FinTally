using Dapper;
using FinTally.Application.Abstractions;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using Microsoft.Data.Sqlite;

namespace FinTally.Infrastructure.Persistence.Repositories;

public sealed class ImportBatchRepository : IImportBatchRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public ImportBatchRepository(ISqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<ImportBatch?> FindActiveBySha256Async(
        BatchType batchType,
        string fileSha256,
        CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        BatchRow? row = await conn.QuerySingleOrDefaultAsync<BatchRow>(
            new CommandDefinition(
                """
                SELECT id AS Id, batch_no AS BatchNo, batch_type AS BatchType, source_file AS SourceFile,
                       file_sha256 AS FileSha256, voucher_count AS VoucherCount, total_rows AS TotalRows,
                       inserted_rows AS InsertedRows, updated_rows AS UpdatedRows, skipped_rows AS SkippedRows,
                       status AS Status, imported_at AS ImportedAt, remark AS Remark
                FROM import_batches
                WHERE batch_type = @BatchType AND file_sha256 = @Sha256 AND status = 'ACTIVE'
                ORDER BY id DESC
                LIMIT 1;
                """,
                new { BatchType = SqliteEnumMapper.ToDb(batchType), Sha256 = fileSha256 },
                cancellationToken: ct));

        return row?.ToEntity();
    }

    public async Task<long> CreateAsync(ImportBatch batch, CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        string importedAt = string.IsNullOrEmpty(batch.ImportedAt) ? SqliteEnumMapper.NowIso() : batch.ImportedAt;

        long id = await session.Connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                INSERT INTO import_batches (
                    batch_no, batch_type, source_file, file_sha256, voucher_count,
                    total_rows, inserted_rows, updated_rows, skipped_rows, status, imported_at, remark
                ) VALUES (
                    @BatchNo, @BatchType, @SourceFile, @FileSha256, @VoucherCount,
                    @TotalRows, @InsertedRows, @UpdatedRows, @SkippedRows, @Status, @ImportedAt, @Remark
                )
                RETURNING id;
                """,
                new
                {
                    batch.BatchNo,
                    BatchType = SqliteEnumMapper.ToDb(batch.BatchType),
                    batch.SourceFile,
                    batch.FileSha256,
                    batch.VoucherCount,
                    batch.TotalRows,
                    batch.InsertedRows,
                    batch.UpdatedRows,
                    batch.SkippedRows,
                    Status = SqliteEnumMapper.ToDb(batch.Status),
                    ImportedAt = importedAt,
                    batch.Remark
                },
                transaction: session.Transaction,
                cancellationToken: ct));

        batch.Id = id;
        batch.ImportedAt = importedAt;
        return id;
    }

    public async Task<IReadOnlyList<ImportBatch>> GetRecentAsync(int limit = 50, CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        IEnumerable<BatchRow> rows = await conn.QueryAsync<BatchRow>(
            new CommandDefinition(
                """
                SELECT id AS Id, batch_no AS BatchNo, batch_type AS BatchType, source_file AS SourceFile,
                       file_sha256 AS FileSha256, voucher_count AS VoucherCount, total_rows AS TotalRows,
                       inserted_rows AS InsertedRows, updated_rows AS UpdatedRows, skipped_rows AS SkippedRows,
                       status AS Status, imported_at AS ImportedAt, remark AS Remark
                FROM import_batches
                ORDER BY id DESC
                LIMIT @Limit;
                """,
                new { Limit = limit },
                cancellationToken: ct));

        return rows.Select(r => r.ToEntity()).ToList();
    }

    public async Task MarkRevertedAsync(long batchId, string remark, CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(
            new CommandDefinition(
                "UPDATE import_batches SET status = 'REVERTED', remark = @Remark WHERE id = @Id;",
                new { Id = batchId, Remark = remark },
                cancellationToken: ct));
    }

    private sealed class BatchRow
    {
        public long Id { get; set; }
        public string BatchNo { get; set; } = string.Empty;
        public string BatchType { get; set; } = string.Empty;
        public string SourceFile { get; set; } = string.Empty;
        public string FileSha256 { get; set; } = string.Empty;
        public int VoucherCount { get; set; }
        public int TotalRows { get; set; }
        public int InsertedRows { get; set; }
        public int UpdatedRows { get; set; }
        public int SkippedRows { get; set; }
        public string Status { get; set; } = "ACTIVE";
        public string ImportedAt { get; set; } = string.Empty;
        public string? Remark { get; set; }

        public ImportBatch ToEntity() => new()
        {
            Id = Id,
            BatchNo = BatchNo,
            BatchType = SqliteEnumMapper.ToBatchType(BatchType),
            SourceFile = SourceFile,
            FileSha256 = FileSha256,
            VoucherCount = VoucherCount,
            TotalRows = TotalRows,
            InsertedRows = InsertedRows,
            UpdatedRows = UpdatedRows,
            SkippedRows = SkippedRows,
            Status = SqliteEnumMapper.ToBatchStatus(Status),
            ImportedAt = ImportedAt,
            Remark = Remark
        };
    }
}
