using Dapper;
using FinTally.Application.Abstractions;
using Microsoft.Data.Sqlite;

namespace FinTally.Infrastructure.Persistence;

/// <summary>
/// 基于 SQLite PRAGMA user_version 的幂等数据库版本迁移器。
/// </summary>
public sealed class SqliteDatabaseInitializer : IDatabaseInitializer
{
    public const int CurrentSchemaVersion = 4;
    private readonly ISqliteConnectionFactory _connectionFactory;

    public SqliteDatabaseInitializer(ISqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        await conn.ExecuteAsync("PRAGMA journal_mode = WAL;");
        int currentVersion = await conn.ExecuteScalarAsync<int>("PRAGMA user_version;");

        if (currentVersion >= CurrentSchemaVersion)
        {
            return;
        }

        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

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

        await tx.CommitAsync(ct);
    }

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
