using System.Diagnostics;
using Dapper;
using FinTally.Application.Models;
using FinTally.Domain.Engines;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;
using FinTally.Infrastructure.Persistence;
using FinTally.Infrastructure.Persistence.Repositories;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace FinTally.Integration.Tests;

public sealed class SqliteDatabaseIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir;
    private readonly DatabaseOptions _options;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteDatabaseInitializer _initializer;

    public SqliteDatabaseIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "FinTallyTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        _options = new DatabaseOptions
        {
            DatabasePath = Path.Combine(_tempDir, "fintally_test.db"),
            BackupDirectory = Path.Combine(_tempDir, "backups"),
            MaxBackupRetentionCount = 3
        };

        _connectionFactory = new SqliteConnectionFactory(_options);
        _initializer = new SqliteDatabaseInitializer(_connectionFactory);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // 忽略临时目录清理占用
            }
        }
    }

    [Fact]
    public async Task MigrationIsIdempotent_AndSupplierAliasResolvesCanonicalSupplier()
    {
        await _initializer.InitializeAsync();
        await _initializer.InitializeAsync();

        var supplierRepo = new SupplierRepository(_connectionFactory);
        Supplier full = await supplierRepo.GetOrCreateByCanonicalNameAsync("示例乙机械有限公司");
        await supplierRepo.AddAliasAsync(full.Id, "示例乙机械");

        Supplier? resolved = await supplierRepo.FindByNameOrAliasAsync("  示例乙机械 ");
        Assert.NotNull(resolved);
        Assert.Equal(full.Id, resolved!.Id);
        Assert.Equal("示例乙机械有限公司", resolved.CanonicalName);
    }

    [Fact]
    public async Task EndToEnd_PurchaseCalculationPersistence_UniqueKey_AndBatchRevert()
    {
        await _initializer.InitializeAsync();

        var supplierRepo = new SupplierRepository(_connectionFactory);
        var materialRepo = new MaterialRepository(_connectionFactory);
        var batchRepo = new ImportBatchRepository(_connectionFactory);
        var purchaseRepo = new PurchaseRepository(_connectionFactory);

        Supplier supplier = await supplierRepo.GetOrCreateByCanonicalNameAsync("示例丙机械有限公司");
        Material mat = await materialRepo.GetOrCreateAsync("RGV3306010006", "抱箍焊合");

        long matBatchId = await batchRepo.CreateAsync(new ImportBatch
        {
            BatchNo = "IMP-M-20261220-001",
            BatchType = BatchType.Material,
            SourceFile = "material.xlsx",
            FileSha256 = "sha_mat_001",
            TotalRows = 1,
            InsertedRows = 1
        });

        await materialRepo.InsertPriceRulesBatchAsync(
        [
            new MaterialPriceRule
            {
                SourceSeqNo = "114",
                SupplierId = supplier.Id,
                MaterialId = mat.Id,
                RawSpecText = "RGV3306010006",
                PricingMode = PricingMode.WeightCappedKg,
                DrawingWeight = 2.500m,
                UnitPrice = 10.55m,
                TaxRate = 0.13m,
                EffectiveFrom = new DateOnly(2026, 1, 1),
                EffectiveTo = new DateOnly(2026, 12, 31),
                ImportBatchId = matBatchId
            }
        ]);

        IReadOnlyList<MaterialPriceRule> activeRules = await materialRepo.GetActivePriceRulesAsync(supplier.Id);
        MaterialPriceRule rule = Assert.Single(activeRules);

        long pBatchId = await batchRepo.CreateAsync(new ImportBatch
        {
            BatchNo = "IMP-P-20261220-001",
            BatchType = BatchType.Purchase,
            SourceFile = "purchase.xlsx",
            FileSha256 = "sha_pur_001",
            VoucherCount = 1,
            TotalRows = 1,
            InsertedRows = 1
        });

        string bizKey = TextNormalizer.BuildPurchaseBusinessKey("PK-2026-12-00008", "PV-2026-04-00161", "抱箍焊合", "RGV3306010006");
        var voucher = new PurchaseVoucher
        {
            DocNo = "PK-2026-12-00008",
            DocDate = new DateOnly(2026, 12, 3),
            DocType = "估价冲回",
            SupplierId = supplier.Id,
            InvoiceNo = "16269241",
            FirstBatchId = pBatchId
        };
        var item = new PurchaseItem
        {
            ImportBatchId = pBatchId,
            LineOrder = 1,
            SourceRowNo = 7,
            WarehouseName = "公司仓库",
            MaterialName = "抱箍焊合",
            Spec = "RGV3306010006",
            Unit = "件",
            Quantity = 37m,
            DeliveryWeight = 2.620m,
            RefDocNo = "PV-2026-04-00161",
            RefYearMonth = "2026-04",
            BusinessKey = bizKey,
            ContentFingerprint = "fp_001"
        };

        (int vCount, int iCount) = await purchaseRepo.BulkInsertVouchersAndItemsAsync([(voucher, (IReadOnlyList<PurchaseItem>)[item])]);
        Assert.Equal(1, vCount);
        Assert.Equal(1, iCount);

        // 唯一约束校验：重复插入相同 business_key 必须被 SQLite 拦截
        await Assert.ThrowsAsync<SqliteException>(async () =>
            await purchaseRepo.BulkInsertVouchersAndItemsAsync([(voucher, (IReadOnlyList<PurchaseItem>)[item])]));

        // 执行核算并落库
        IReadOnlyList<PurchaseDetailView> detailsBefore = await purchaseRepo.QueryDetailsAsync(new PurchaseQueryFilter());
        long itemId = Assert.Single(detailsBefore).PurchaseItemId;

        PricingCalculationResult calcResult = PricingCalculator.Calculate(
            new PricingCalculationInput(rule.PricingMode, 37m, 2.620m, rule.DrawingWeight, rule.UnitPrice!.Value, rule.TaxRate));

        int updated = await purchaseRepo.SaveCalculationsBatchAsync(
        [
            (itemId, CalcStatus.Calculated, new PurchaseCalculation
            {
                PurchaseItemId = itemId,
                PriceRuleId = rule.Id,
                PriceMatchSource = PriceMatchSource.RefDocMonth,
                PriceMatchKey = "2026-04",
                AppliedPricingMode = calcResult.AppliedPricingMode,
                AppliedDrawingWeight = calcResult.AppliedDrawingWeight,
                BillableUnitWeight = calcResult.BillableUnitWeight,
                UnitWeightDeviation = calcResult.UnitWeightDeviation,
                IsOverweightCapped = calcResult.IsOverweightCapped,
                AppliedUnitPrice = calcResult.AppliedUnitPrice,
                ComputedUnitPriceExact = calcResult.ComputedUnitPriceExact,
                AppliedTaxRate = calcResult.AppliedTaxRate,
                NetAmount = calcResult.NetAmount,
                TaxAmount = calcResult.TaxAmount,
                GrossAmount = calcResult.GrossAmount
            })
        ]);
        Assert.Equal(1, updated);

        PurchaseDetailView detailAfter = Assert.Single(await purchaseRepo.QueryDetailsAsync(new PurchaseQueryFilter(SupplierId: supplier.Id)));
        Assert.Equal(CalcStatus.Calculated, detailAfter.CalcStatus);
        Assert.Equal(0m, detailAfter.UnitWeightDeviation);
        Assert.True(detailAfter.IsOverweightCapped);
        Assert.Equal(976.06m, detailAfter.GrossAmount);
        Assert.Equal(863.77m, detailAfter.NetAmount);
        Assert.Equal(112.29m, detailAfter.TaxAmount);

        // 批次撤销校验
        Assert.True(await purchaseRepo.CanRevertBatchAsync(pBatchId));
        int reverted = await purchaseRepo.RevertBatchItemsAsync(pBatchId);
        Assert.Equal(1, reverted);
        Assert.Empty(await purchaseRepo.QueryDetailsAsync(new PurchaseQueryFilter()));
    }

    [Fact]
    public async Task PerformanceAndPrecision_100kRowsBulkInsertAndExactSqlSum()
    {
        await _initializer.InitializeAsync();

        var supplierRepo = new SupplierRepository(_connectionFactory);
        var materialRepo = new MaterialRepository(_connectionFactory);
        var batchRepo = new ImportBatchRepository(_connectionFactory);
        var purchaseRepo = new PurchaseRepository(_connectionFactory);

        Supplier supplier = await supplierRepo.GetOrCreateByCanonicalNameAsync("压力测试精密机械有限公司");
        Material mat = await materialRepo.GetOrCreateAsync("BENCH-001", "标准测试件");

        long matBatchId = await batchRepo.CreateAsync(new ImportBatch
        {
            BatchNo = "IMP-M-BENCH",
            BatchType = BatchType.Material,
            SourceFile = "bench_mat.xlsx",
            FileSha256 = "sha_bench_mat"
        });
        await materialRepo.InsertPriceRulesBatchAsync(
        [
            new MaterialPriceRule
            {
                SupplierId = supplier.Id,
                MaterialId = mat.Id,
                RawSpecText = "BENCH-001",
                PricingMode = PricingMode.WeightCappedKg,
                DrawingWeight = 2.50m,
                UnitPrice = 11.13m,
                TaxRate = 0.13m,
                EffectiveFrom = new DateOnly(2026, 1, 1),
                EffectiveTo = new DateOnly(2026, 12, 31),
                ImportBatchId = matBatchId
            }
        ]);

        long batchId = await batchRepo.CreateAsync(new ImportBatch
        {
            BatchNo = "IMP-P-BENCH-100K",
            BatchType = BatchType.Purchase,
            SourceFile = "bench_100k.xlsx",
            FileSha256 = "sha_bench_100k"
        });

        const int voucherTotal = 1_000;
        const int itemsPerVoucher = 100;
        const int totalRows = voucherTotal * itemsPerVoucher;

        var payload = new List<(PurchaseVoucher, IReadOnlyList<PurchaseItem>)>(voucherTotal);
        for (int v = 0; v < voucherTotal; v++)
        {
            string docNo = $"PK-2026-12-{v + 1:D5}";
            var voucher = new PurchaseVoucher
            {
                DocNo = docNo,
                DocDate = new DateOnly(2026, 12, 18),
                DocType = "估价冲回",
                SupplierId = supplier.Id,
                FirstBatchId = batchId
            };

            var items = new List<PurchaseItem>(itemsPerVoucher);
            for (int j = 0; j < itemsPerVoucher; j++)
            {
                string refNo = $"PV-2026-{(j % 12) + 1:D2}-{v * itemsPerVoucher + j + 1:D6}";
                items.Add(new PurchaseItem
                {
                    ImportBatchId = batchId,
                    LineOrder = j + 1,
                    SourceRowNo = j + 7,
                    WarehouseName = "公司仓库",
                    MaterialName = "标准测试件",
                    Spec = "BENCH-001",
                    Unit = "件",
                    Quantity = 100.01m, // 2 位小数检验 10 万行定点聚合零漂移
                    DeliveryWeight = 2.35m,
                    RefDocNo = refNo,
                    RefYearMonth = $"2026-{(j % 12) + 1:D2}",
                    BusinessKey = $"{docNo}|{refNo}|标准测试件|BENCH-001",
                    ContentFingerprint = "fp_bench"
                });
            }

            payload.Add((voucher, items));
        }

        var swInsert = Stopwatch.StartNew();
        (int insertedVouchers, int insertedItems) = await purchaseRepo.BulkInsertVouchersAndItemsAsync(payload);
        swInsert.Stop();

        Assert.Equal(voucherTotal, insertedVouchers);
        Assert.Equal(totalRows, insertedItems);

        // 查询全部 10 万行定点整型 SUM 汇总并核验零精度误差
        var swSum = Stopwatch.StartNew();
        PurchaseTotalsSummary totals = await purchaseRepo.QueryTotalsAsync(new PurchaseQueryFilter(ImportBatchId: batchId));
        swSum.Stop();

        _output.WriteLine($"100,000 行批量入库耗时：{swInsert.ElapsedMilliseconds} ms；100,000 行 SQL 精确汇总耗时：{swSum.ElapsedMilliseconds} ms");

        Assert.Equal(totalRows, totals.RowCount);
        Assert.Equal(totalRows * 100.01m, totals.TotalQuantity); // 10,001,000.00 精确无浮点漂移！
        Assert.True(swInsert.ElapsedMilliseconds < 5000, $"10 万行入库耗时 {swInsert.ElapsedMilliseconds}ms 超出 5000ms 阈值");
        Assert.True(swSum.ElapsedMilliseconds < 1000, $"10 万行 SQL 汇总耗时 {swSum.ElapsedMilliseconds}ms 超出 1000ms 阈值");
    }

    [Fact]
    public async Task OnlineBackup_CreatesVerifiedSnapshot_PrunesOldBackups_AndRestoresCleanly()
    {
        await _initializer.InitializeAsync();
        var supplierRepo = new SupplierRepository(_connectionFactory);
        var backupService = new SqliteBackupService(_connectionFactory, _options);

        await supplierRepo.GetOrCreateByCanonicalNameAsync("原始保留供应商");
        BackupInfo snap1 = await backupService.CreateOnlineBackupAsync("Snap1");
        Assert.True(File.Exists(snap1.FilePath));

        // 写入新数据后再创建 3 份备份验证 MaxBackupRetentionCount = 3 的清理策略
        await supplierRepo.GetOrCreateByCanonicalNameAsync("后续新增供应商");
        await Task.Delay(20);
        await backupService.CreateOnlineBackupAsync("Snap2");
        await Task.Delay(20);
        await backupService.CreateOnlineBackupAsync("Snap3");
        await Task.Delay(20);
        await backupService.CreateOnlineBackupAsync("Snap4");

        // 应保留最近 3 份，Snap1 被清理前我们先拷贝一份用于恢复测试的场景改用单独验证：
        IReadOnlyList<BackupInfo> list = backupService.ListBackups();
        Assert.Equal(3, list.Count);

        // 验证从 Snap2 之前的独立备份恢复数据
        var freshBackupPath = Path.Combine(_tempDir, "manual_restore_source.db");
        File.Copy(list.Last().FilePath, freshBackupPath, overwrite: true);

        await supplierRepo.GetOrCreateByCanonicalNameAsync("待回滚丢弃供应商");
        Assert.NotNull(await supplierRepo.FindByNameOrAliasAsync("待回滚丢弃供应商"));

        await backupService.RestoreFromBackupAsync(freshBackupPath);

        Assert.NotNull(await supplierRepo.FindByNameOrAliasAsync("原始保留供应商"));
        Assert.Null(await supplierRepo.FindByNameOrAliasAsync("待回滚丢弃供应商"));
    }

    [Fact]
    public async Task P0_3_RestoreOldestBackupAtRetentionLimit_DoesNotSelfDeleteTargetFile()
    {
        await _initializer.InitializeAsync();
        var supplierRepo = new SupplierRepository(_connectionFactory);
        var backupService = new SqliteBackupService(_connectionFactory, _options); // MaxBackupRetentionCount = 3

        await supplierRepo.GetOrCreateByCanonicalNameAsync("最早快照保留供应商");
        BackupInfo oldest = await backupService.CreateOnlineBackupAsync("OldestAtCap");
        await Task.Delay(25);

        await supplierRepo.GetOrCreateByCanonicalNameAsync("后续临时供应商A");
        await backupService.CreateOnlineBackupAsync("SnapB");
        await Task.Delay(25);

        await supplierRepo.GetOrCreateByCanonicalNameAsync("后续临时供应商B");
        await backupService.CreateOnlineBackupAsync("SnapC");
        await Task.Delay(25);

        // 此时 backup 目录恰有 3 份，oldest 正是最旧的第 3 份！
        // 修复 P0-3 前，RestoreFromBackupAsync 创建 PreRestoreSafety 触发裁剪会把 oldest 自己删掉导致崩溃
        await backupService.RestoreFromBackupAsync(oldest.FilePath);

        Assert.True(File.Exists(oldest.FilePath));
        Assert.NotNull(await supplierRepo.FindByNameOrAliasAsync("最早快照保留供应商"));
        Assert.Null(await supplierRepo.FindByNameOrAliasAsync("后续临时供应商B"));
    }

    [Fact]
    public async Task P0_1_UnitOfWork_RollsBackBatchAndSupplierAtomicallyOnMidwayFailure()
    {
        await _initializer.InitializeAsync();
        var supplierRepo = new SupplierRepository(_connectionFactory);
        var batchRepo = new ImportBatchRepository(_connectionFactory);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await _connectionFactory.ExecuteInTransactionAsync(async token =>
            {
                await supplierRepo.GetOrCreateByCanonicalNameAsync("应被回滚的临时供应商", ct: token);
                await batchRepo.CreateAsync(new ImportBatch
                {
                    BatchNo = "IMP-ROLLBACK-001",
                    BatchType = BatchType.Purchase,
                    SourceFile = "fail.xlsx",
                    FileSha256 = "sha_rollback_001"
                }, token);

                throw new InvalidOperationException("模拟中途写入失败");
            });
        });

        Assert.Null(await supplierRepo.FindByNameOrAliasAsync("应被回滚的临时供应商"));
        Assert.Null(await batchRepo.FindActiveBySha256Async(BatchType.Purchase, "sha_rollback_001"));
    }

    [Fact]
    public async Task MigrationV4ToV5_NormalizesAllExistingTablesTo2Decimals_IncludingLockedRevisionsReconciliationAndRestoredBackups()
    {
        await _initializer.InitializeAsync();

        string now = SqliteEnumMapper.NowIso();

        long ruleUnlockedId;
        long ruleLockedId;
        long ruleTinyWeightId;
        long itemUnlockedId;
        long itemLockedId;
        long revisionId;
        long reconSessionId;
        long reconItemMatchedId;
        long reconItemInternalOnlyId;

        await using (SqliteConnection conn = await _connectionFactory.OpenConnectionAsync())
        {
            long supId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO suppliers (canonical_name, is_active, created_at)
                VALUES ('诸城市迁移测试机械有限公司', 1, @Now);
                SELECT last_insert_rowid();
                """,
                new { Now = now });

            long matUnlockedId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO materials (spec_code, material_name, unit, updated_at) VALUES ('MIG-UNLOCKED', '未锁测试件', '件', @Now); SELECT last_insert_rowid();",
                new { Now = now });
            long matLockedId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO materials (spec_code, material_name, unit, updated_at) VALUES ('MIG-LOCKED', '已锁测试件', '件', @Now); SELECT last_insert_rowid();",
                new { Now = now });
            long matTinyId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO materials (spec_code, material_name, unit, updated_at) VALUES ('MIG-TINY', '极轻测试件', '件', @Now); SELECT last_insert_rowid();",
                new { Now = now });

            long matBatchId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO import_batches (batch_no, batch_type, source_file, file_sha256, status, imported_at)
                VALUES ('IMP-M-MIG-01', 'MATERIAL', 'm.xlsx', 'sha_m_mig', 'ACTIVE', @Now);
                SELECT last_insert_rowid();
                """,
                new { Now = now });
            long purBatchId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO import_batches (batch_no, batch_type, source_file, file_sha256, status, imported_at)
                VALUES ('IMP-P-MIG-01', 'PURCHASE', 'p.xlsx', 'sha_p_mig', 'ACTIVE', @Now);
                SELECT last_insert_rowid();
                """,
                new { Now = now });

            // 规则 1：图重 2.505 -> 2.51，单价 11.125 -> 11.13，税率 1.5% (15_000) 原样保留
            ruleUnlockedId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO material_price_rules
                    (supplier_id, material_id, raw_spec_text, pricing_mode, drawing_weight_scaled6, unit_price_scaled6, tax_rate_scaled6, effective_from, effective_to, is_voided, import_batch_id, created_at)
                VALUES
                    (@SupId, @MatId, 'MIG-UNLOCKED', 'WEIGHT_CAPPED_KG', 2505000, 11125000, 15000, '2026-01-01', '2026-12-31', 0, @BatchId, @Now);
                SELECT last_insert_rowid();
                """,
                new { SupId = supId, MatId = matUnlockedId, BatchId = matBatchId, Now = now });

            // 规则 2（即使被已核销锁定核算引用，也一律四舍五入归整至 2 位：2.505 -> 2.51，11.125 -> 11.13）
            ruleLockedId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO material_price_rules
                    (supplier_id, material_id, raw_spec_text, pricing_mode, drawing_weight_scaled6, unit_price_scaled6, tax_rate_scaled6, effective_from, effective_to, is_voided, import_batch_id, created_at)
                VALUES
                    (@SupId, @MatId, 'MIG-LOCKED', 'WEIGHT_CAPPED_KG', 2505000, 11125000, 130000, '2026-01-01', '2026-12-31', 0, @BatchId, @Now);
                SELECT last_insert_rowid();
                """,
                new { SupId = supId, MatId = matLockedId, BatchId = matBatchId, Now = now });

            // 规则 3（极小正图重 0.004kg）：归整后保底 0.01kg，防止破坏公斤封顶合法性
            ruleTinyWeightId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO material_price_rules
                    (supplier_id, material_id, raw_spec_text, pricing_mode, drawing_weight_scaled6, unit_price_scaled6, tax_rate_scaled6, effective_from, effective_to, is_voided, import_batch_id, created_at)
                VALUES
                    (@SupId, @MatId, 'MIG-TINY', 'WEIGHT_CAPPED_KG', 4000, 10000000, 130000, '2026-01-01', '2026-12-31', 0, @BatchId, @Now);
                SELECT last_insert_rowid();
                """,
                new { SupId = supId, MatId = matTinyId, BatchId = matBatchId, Now = now });

            long voucherId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO purchase_vouchers (doc_no, doc_date, doc_type, supplier_id, first_batch_id, created_at, updated_at)
                VALUES ('PK-2026-12-00088', '2026-12-18', '估价冲回', @SupId, @BatchId, @Now, @Now);
                SELECT last_insert_rowid();
                """,
                new { SupId = supId, BatchId = purBatchId, Now = now });

            // 明细 1（未锁定，3 位数量/送货重量 + 4 位核算金额）
            itemUnlockedId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO purchase_items
                    (voucher_id, import_batch_id, line_order, source_row_no, warehouse_name, material_name, spec, unit,
                     quantity_scaled6, delivery_weight_scaled6, ref_doc_no, ref_year_month, business_key, content_fingerprint,
                     calc_status, reconcile_status, is_locked, created_at, updated_at)
                VALUES
                    (@VoucherId, @BatchId, 1, 7, '公司仓库', '未锁测试件', 'MIG-UNLOCKED', '件',
                     100005000, 2345000, 'PV-2026-06-00001', '2026-06', 'PK-2026-12-00088|PV-2026-06-00001|未锁测试件|MIG-UNLOCKED', 'old_fp',
                     'CALCULATED', 'UNRECONCILED', 0, @Now, @Now);
                SELECT last_insert_rowid();
                """,
                new { VoucherId = voucherId, BatchId = purBatchId, Now = now });

            // 明细 2（已核销锁定 is_locked = 1，同样一律四舍五入至 2 位）
            itemLockedId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO purchase_items
                    (voucher_id, import_batch_id, line_order, source_row_no, warehouse_name, material_name, spec, unit,
                     quantity_scaled6, delivery_weight_scaled6, ref_doc_no, ref_year_month, business_key, content_fingerprint,
                     calc_status, reconcile_status, is_locked, created_at, updated_at)
                VALUES
                    (@VoucherId, @BatchId, 2, 8, '公司仓库', '已锁测试件', 'MIG-LOCKED', '件',
                     100005000, 2345000, 'PV-2026-06-00002', '2026-06', 'PK-2026-12-00088|PV-2026-06-00002|已锁测试件|MIG-LOCKED', 'locked_fp',
                     'CALCULATED', 'MATCHED', 1, @Now, @Now);
                SELECT last_insert_rowid();
                """,
                new { VoucherId = voucherId, BatchId = purBatchId, Now = now });

            // 冲突历史快照（3 位原数量 99.124 -> 99.12，原送货重 2.345 -> 2.35）
            revisionId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO purchase_item_revisions
                    (purchase_item_id, overwritten_by_batch_id, prev_warehouse_name, prev_unit,
                     prev_quantity_scaled6, prev_delivery_weight_scaled6, prev_ref_year_month,
                     prev_content_fingerprint, overwritten_at)
                VALUES
                    (@ItemId, @BatchId, '公司仓库', '件', 99124000, 2345000, '2026-06', 'old_rev_fp', @Now);
                SELECT last_insert_rowid();
                """,
                new { ItemId = itemUnlockedId, BatchId = purBatchId, Now = now });

            await conn.ExecuteAsync(
                """
                INSERT INTO purchase_calculations
                    (purchase_item_id, price_rule_id, price_match_source, price_match_key, applied_pricing_mode,
                     applied_drawing_weight_scaled6, billable_unit_weight_scaled6, unit_weight_deviation_scaled6,
                     is_overweight_capped, applied_unit_price_scaled6, computed_unit_price_exact, applied_tax_rate_scaled6,
                     net_amount_scaled4, tax_amount_scaled4, gross_amount_scaled4, calculated_at)
                VALUES
                    (@UnlockedItemId, @UnlockedRuleId, 'REF_DOC_MONTH', '2026-06', 'WEIGHT_CAPPED_KG',
                     2505000, 2345000, -160000, 0, 11125000, '26.088125', 15000,
                     25703875, 385558, 26089433, @Now),
                    (@LockedItemId, @LockedRuleId, 'REF_DOC_MONTH', '2026-06', 'WEIGHT_CAPPED_KG',
                     2500000, 2345000, -155000, 0, 11125000, '26.088125', 130000,
                     23086836, 3001289, 26088125, @Now);
                """,
                new
                {
                    UnlockedItemId = itemUnlockedId,
                    UnlockedRuleId = ruleUnlockedId,
                    LockedItemId = itemLockedId,
                    LockedRuleId = ruleLockedId,
                    Now = now
                });

            // 历史对账会话与明细（含 4 位金额与 3 位数量/重量）
            reconSessionId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO reconciliation_sessions
                    (session_no, supplier_id, date_from, date_to, supplier_file_name, supplier_file_sha256,
                     tolerance_amount_scaled4, internal_count, supplier_count, matched_count, tolerance_matched_count,
                     discrepancy_count, internal_gross_total_scaled4, supplier_gross_total_scaled4, diff_gross_total_scaled4,
                     status, created_at)
                VALUES
                    ('REC-MIG-01', @SupId, '2026-12-01', '2026-12-31', 'sup.xlsx', 'sha_sup',
                     150, 2, 1, 1, 0, 1, 26088125, 26088150, 25, 'CONFIRMED', @Now);
                SELECT last_insert_rowid();
                """,
                new { SupId = supId, Now = now });

            reconItemMatchedId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO reconciliation_items
                    (session_id, match_type, match_status, purchase_item_id, supplier_row_no, business_key, doc_no, ref_doc_no,
                     material_name, spec, internal_qty_scaled6, supplier_qty_scaled6, internal_weight_scaled6, supplier_weight_scaled6,
                     internal_gross_scaled4, supplier_gross_scaled4, diff_gross_scaled4)
                VALUES
                    (@Sid, 'EXACT_KEY', 'MATCHED', @LockedItemId, 5, 'K1', 'PK-2026-12-00088', 'PV-2026-06-00002',
                     '已锁测试件', 'MIG-LOCKED', 100005000, 100004000, 2345000, 2344000,
                     26088125, 26088150, 25);
                SELECT last_insert_rowid();
                """,
                new { Sid = reconSessionId, LockedItemId = itemLockedId });

            reconItemInternalOnlyId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO reconciliation_items
                    (session_id, match_type, match_status, purchase_item_id, supplier_row_no, business_key, doc_no, ref_doc_no,
                     material_name, spec, internal_qty_scaled6, supplier_qty_scaled6, internal_weight_scaled6, supplier_weight_scaled6,
                     internal_gross_scaled4, supplier_gross_scaled4, diff_gross_scaled4)
                VALUES
                    (@Sid, 'UNMATCHED', 'INTERNAL_ONLY', @UnlockedItemId, NULL, 'K2', 'PK-2026-12-00088', 'PV-2026-06-00001',
                     '未锁测试件', 'MIG-UNLOCKED', 100005000, NULL, 2345000, NULL,
                     1234550, NULL, -1234550);
                SELECT last_insert_rowid();
                """,
                new { Sid = reconSessionId, UnlockedItemId = itemUnlockedId });

            // 旧版 4 位容差残值 0.0150 (150) -> 归整为 0.02 (200)
            await conn.ExecuteAsync(
                "UPDATE app_settings SET setting_value = '150' WHERE setting_key = 'tolerance_amount_scaled4';");

            // 回退 user_version = 4 模拟旧库升级，并先拷贝出一份旧版 v4 备份用于测试恢复旧备份自动迁移
            await conn.ExecuteAsync("PRAGMA user_version = 4;");
        }

        string legacyV4BackupPath = Path.Combine(_tempDir, "legacy_v4_backup.db");
        var backupService = new SqliteBackupService(_connectionFactory, _options);
        await backupService.ExportBackupSnapshotAsync(legacyV4BackupPath);

        // 执行启动初始化（触发 v4 -> v5 迁移），并二次调用验证严格幂等
        await _initializer.InitializeAsync();
        await _initializer.InitializeAsync();

        await AssertAllTablesNormalizedTo2DecimalsAsync(
            itemUnlockedId, itemLockedId, revisionId, ruleUnlockedId, ruleLockedId, ruleTinyWeightId,
            reconSessionId, reconItemMatchedId, reconItemInternalOnlyId);

        // 验证恢复旧版 Schema v4 备份后，自动执行迁移将所有历史数据四舍五入归整至 2 位小数
        await backupService.RestoreFromBackupAsync(legacyV4BackupPath);
        await AssertAllTablesNormalizedTo2DecimalsAsync(
            itemUnlockedId, itemLockedId, revisionId, ruleUnlockedId, ruleLockedId, ruleTinyWeightId,
            reconSessionId, reconItemMatchedId, reconItemInternalOnlyId);
    }

    private async Task AssertAllTablesNormalizedTo2DecimalsAsync(
        long itemUnlockedId,
        long itemLockedId,
        long revisionId,
        long ruleUnlockedId,
        long ruleLockedId,
        long ruleTinyWeightId,
        long reconSessionId,
        long reconItemMatchedId,
        long reconItemInternalOnlyId)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync();
        Assert.Equal(SqliteDatabaseInitializer.CurrentSchemaVersion, await conn.ExecuteScalarAsync<int>("PRAGMA user_version;"));
        Assert.Equal("ok", await conn.ExecuteScalarAsync<string>("PRAGMA integrity_check;"));
        Assert.Empty(await conn.QueryAsync("PRAGMA foreign_key_check;"));

        // 1. 未锁定与已锁定采购明细均已归整至 2 位小数且指纹同步刷新
        var unlockedItem = await conn.QuerySingleAsync<(long Qty, long? Deliv, string Fp)>(
            "SELECT quantity_scaled6, delivery_weight_scaled6, content_fingerprint FROM purchase_items WHERE id = @Id;",
            new { Id = itemUnlockedId });
        Assert.Equal(100_010_000L, unlockedItem.Qty);
        Assert.Equal(2_350_000L, unlockedItem.Deliv);
        Assert.NotEqual("old_fp", unlockedItem.Fp);

        var lockedItem = await conn.QuerySingleAsync<(long Qty, long? Deliv, string Fp)>(
            "SELECT quantity_scaled6, delivery_weight_scaled6, content_fingerprint FROM purchase_items WHERE id = @Id;",
            new { Id = itemLockedId });
        Assert.Equal(100_010_000L, lockedItem.Qty);
        Assert.Equal(2_350_000L, lockedItem.Deliv);
        Assert.NotEqual("locked_fp", lockedItem.Fp);

        // 2. 冲突覆盖历史快照已归整（99.124 -> 99.12，2.345 -> 2.35）
        var rev = await conn.QuerySingleAsync<(long Qty, long? Deliv, string Fp)>(
            "SELECT prev_quantity_scaled6, prev_delivery_weight_scaled6, prev_content_fingerprint FROM purchase_item_revisions WHERE id = @Id;",
            new { Id = revisionId });
        Assert.Equal(99_120_000L, rev.Qty);
        Assert.Equal(2_350_000L, rev.Deliv);
        Assert.NotEqual("old_rev_fp", rev.Fp);

        // 3. 未锁定核算快照（税率 1.5% 完好，金额 + 税额 ≡ 价税合计）
        var unlockedCalc = await conn.QuerySingleAsync<(long DrawW, long BillW, long? DevW, long UnitP, string ExactP, long TaxR, long Net, long Tax, long Gross)>(
            """
            SELECT applied_drawing_weight_scaled6, billable_unit_weight_scaled6, unit_weight_deviation_scaled6,
                   applied_unit_price_scaled6, computed_unit_price_exact, applied_tax_rate_scaled6,
                   net_amount_scaled4, tax_amount_scaled4, gross_amount_scaled4
            FROM purchase_calculations WHERE purchase_item_id = @Id;
            """,
            new { Id = itemUnlockedId });
        Assert.Equal(2_510_000L, unlockedCalc.DrawW);
        Assert.Equal(2_350_000L, unlockedCalc.BillW);
        Assert.Equal(-160_000L, unlockedCalc.DevW);
        Assert.Equal(11_130_000L, unlockedCalc.UnitP);
        Assert.Equal("26.16", unlockedCalc.ExactP);
        Assert.Equal(15_000L, unlockedCalc.TaxR);
        Assert.Equal(25_776_000L, unlockedCalc.Net);
        Assert.Equal(386_600L, unlockedCalc.Tax);
        Assert.Equal(26_162_600L, unlockedCalc.Gross);
        Assert.Equal(unlockedCalc.Gross, unlockedCalc.Net + unlockedCalc.Tax);

        // 4. 已锁定核算快照同样一律四舍五入重算（2.35 * 11.13 = 26.16；26.16 * 100.01 = 2616.26；13% 非税 2315.27，税额 300.99）
        var lockedCalc = await conn.QuerySingleAsync<(long DrawW, long BillW, long? DevW, long UnitP, string ExactP, long Net, long Tax, long Gross)>(
            """
            SELECT applied_drawing_weight_scaled6, billable_unit_weight_scaled6, unit_weight_deviation_scaled6,
                   applied_unit_price_scaled6, computed_unit_price_exact,
                   net_amount_scaled4, tax_amount_scaled4, gross_amount_scaled4
            FROM purchase_calculations WHERE purchase_item_id = @Id;
            """,
            new { Id = itemLockedId });
        Assert.Equal(2_500_000L, lockedCalc.DrawW);
        Assert.Equal(2_350_000L, lockedCalc.BillW);
        Assert.Equal(-150_000L, lockedCalc.DevW);
        Assert.Equal(11_130_000L, lockedCalc.UnitP);
        Assert.Equal("26.16", lockedCalc.ExactP);
        Assert.Equal(23_152_700L, lockedCalc.Net);
        Assert.Equal(3_009_900L, lockedCalc.Tax);
        Assert.Equal(26_162_600L, lockedCalc.Gross);
        Assert.Equal(lockedCalc.Gross, lockedCalc.Net + lockedCalc.Tax);

        // 5. 全部物料价格规则均已归整（含被锁定记录引用的规则）；1.5% 税率完好；极小图重保底 0.01kg
        var rUnlocked = await conn.QuerySingleAsync<(long DrawW, long? UnitP, long TaxR)>(
            "SELECT drawing_weight_scaled6, unit_price_scaled6, tax_rate_scaled6 FROM material_price_rules WHERE id = @Id;",
            new { Id = ruleUnlockedId });
        Assert.Equal(2_510_000L, rUnlocked.DrawW);
        Assert.Equal(11_130_000L, rUnlocked.UnitP);
        Assert.Equal(15_000L, rUnlocked.TaxR);

        var rLocked = await conn.QuerySingleAsync<(long DrawW, long? UnitP)>(
            "SELECT drawing_weight_scaled6, unit_price_scaled6 FROM material_price_rules WHERE id = @Id;",
            new { Id = ruleLockedId });
        Assert.Equal(2_510_000L, rLocked.DrawW);
        Assert.Equal(11_130_000L, rLocked.UnitP);

        long tinyDrawW = await conn.ExecuteScalarAsync<long>(
            "SELECT drawing_weight_scaled6 FROM material_price_rules WHERE id = @Id;",
            new { Id = ruleTinyWeightId });
        Assert.Equal(10_000L, tinyDrawW);

        // 6. 历史对账明细与会话汇总均已四舍五入至 2 位且差额一致
        var reconMatched = await conn.QuerySingleAsync<(long? IQty, long? SQty, long? IW, long? SW, long? IG, long? SG, long? DG)>(
            """
            SELECT internal_qty_scaled6, supplier_qty_scaled6, internal_weight_scaled6, supplier_weight_scaled6,
                   internal_gross_scaled4, supplier_gross_scaled4, diff_gross_scaled4
            FROM reconciliation_items WHERE id = @Id;
            """,
            new { Id = reconItemMatchedId });
        Assert.Equal(100_010_000L, reconMatched.IQty); // 100.005 -> 100.01
        Assert.Equal(100_000_000L, reconMatched.SQty); // 100.004 -> 100.00
        Assert.Equal(2_350_000L, reconMatched.IW);     // 2.345 -> 2.35
        Assert.Equal(2_340_000L, reconMatched.SW);     // 2.344 -> 2.34
        Assert.Equal(26_088_100L, reconMatched.IG);    // 2608.8125 -> 2608.81
        Assert.Equal(26_088_200L, reconMatched.SG);    // 2608.8150 -> 2608.82
        Assert.Equal(100L, reconMatched.DG);           // 2608.82 - 2608.81 = 0.01

        var reconIntOnly = await conn.QuerySingleAsync<(long? IG, long? SG, long? DG)>(
            "SELECT internal_gross_scaled4, supplier_gross_scaled4, diff_gross_scaled4 FROM reconciliation_items WHERE id = @Id;",
            new { Id = reconItemInternalOnlyId });
        Assert.Equal(1_234_600L, reconIntOnly.IG);     // 123.4550 -> 123.46
        Assert.Null(reconIntOnly.SG);
        Assert.Equal(-1_234_600L, reconIntOnly.DG);    // -123.46

        var reconSess = await conn.QuerySingleAsync<(long Tol, long IG, long SG, long DG)>(
            "SELECT tolerance_amount_scaled4, internal_gross_total_scaled4, supplier_gross_total_scaled4, diff_gross_total_scaled4 FROM reconciliation_sessions WHERE id = @Id;",
            new { Id = reconSessionId });
        Assert.Equal(200L, reconSess.Tol);             // 0.0150 -> 0.02
        Assert.Equal(26_088_100L, reconSess.IG);       // 2608.8125 -> 2608.81
        Assert.Equal(26_088_200L, reconSess.SG);       // 2608.8150 -> 2608.82
        Assert.Equal(100L, reconSess.DG);              // 0.01

        // 7. 系统容差残值 0.0150 (150) 已归整为 0.02 (200)
        string? tolVal = await conn.ExecuteScalarAsync<string?>(
            "SELECT setting_value FROM app_settings WHERE setting_key = 'tolerance_amount_scaled4';");
        Assert.Equal("200", tolVal);
    }

    [Fact]
    public async Task SchemaV6_AddsIndexes_AllowsPricingModeMismatch_AndSupportsDraftReconBatchRevert()
    {
        var initializer = new SqliteDatabaseInitializer(_connectionFactory);
        await initializer.InitializeAsync();
        await initializer.InitializeAsync();

        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync();
        Assert.Equal(6, await conn.ExecuteScalarAsync<int>("PRAGMA user_version;"));
        Assert.Equal("ok", await conn.ExecuteScalarAsync<string>("PRAGMA integrity_check;"));
        Assert.Empty(await conn.QueryAsync("PRAGMA foreign_key_check;"));

        string[] expectedIndexes =
        [
            "idx_recon_items_purchase_item",
            "idx_revisions_item",
            "idx_calc_price_rule",
            "idx_price_rules_material",
            "idx_price_rules_batch",
            "idx_vouchers_date_docno",
            "idx_vouchers_supplier_date_docno",
            "idx_supplier_aliases_supplier",
            "idx_recon_sessions_supplier"
        ];
        var existingIndexes = (await conn.QueryAsync<string>("SELECT name FROM sqlite_master WHERE type = 'index';")).ToHashSet(StringComparer.Ordinal);
        foreach (string idx in expectedIndexes)
        {
            Assert.Contains(idx, existingIndexes);
        }

        var supplierRepo = new SupplierRepository(_connectionFactory);
        var batchRepo = new ImportBatchRepository(_connectionFactory);
        var purchaseRepo = new PurchaseRepository(_connectionFactory);
        var reconRepo = new ReconciliationRepository(_connectionFactory);

        Supplier sup = await supplierRepo.GetOrCreateByCanonicalNameAsync("示例测试供应商");
        long b1 = await batchRepo.CreateAsync(new ImportBatch { BatchNo = "B1", BatchType = BatchType.Purchase, SourceFile = "b1.xlsx", FileSha256 = "sha_b1" });
        var v1 = new PurchaseVoucher { DocNo = "PK-V6-1", DocDate = new DateOnly(2026, 5, 1), SupplierId = sup.Id, FirstBatchId = b1 };
        var i1 = new PurchaseItem
        {
            ImportBatchId = b1, LineOrder = 1, SourceRowNo = 1, MaterialName = "测试件", Spec = "V6-01",
            Quantity = 10m, BusinessKey = "PK-V6-1||测试件|V6-01", ContentFingerprint = "fp1",
            CalcStatus = CalcStatus.PricingModeMismatch
        };
        await purchaseRepo.BulkInsertVouchersAndItemsAsync([(v1, [i1])]);

        long itemId = await conn.ExecuteScalarAsync<long>("SELECT id FROM purchase_items WHERE business_key = 'PK-V6-1||测试件|V6-01';");
        var session = new ReconciliationSession
        {
            SessionNo = "REC-V6-DRAFT", SupplierId = sup.Id, DateFrom = new DateOnly(2026, 5, 1), DateTo = new DateOnly(2026, 5, 31),
            SupplierFileName = "sup.xlsx", SupplierFileSha256 = "sha_sup", Status = ReconciliationSessionStatus.Draft
        };
        await reconRepo.SaveSessionAsync(session, [new ReconciliationItem { MatchType = ReconcileMatchType.Unmatched, MatchStatus = ReconcileMatchStatus.InternalOnly, PurchaseItemId = itemId }]);

        int deleted = await purchaseRepo.RevertBatchItemsAsync(b1);
        Assert.Equal(1, deleted);
        Assert.Null(await conn.ExecuteScalarAsync<long?>("SELECT purchase_item_id FROM reconciliation_items WHERE session_id = @Sid;", new { Sid = session.Id }));
    }

    [Fact]
    public async Task MultiBatchRevertChain_BlocksOutOfOrderRevert_AndCrossSessionUnconfirmProtectsOtherConfirmed()
    {
        var initializer = new SqliteDatabaseInitializer(_connectionFactory);
        await initializer.InitializeAsync();

        var supplierRepo = new SupplierRepository(_connectionFactory);
        var batchRepo = new ImportBatchRepository(_connectionFactory);
        var purchaseRepo = new PurchaseRepository(_connectionFactory);
        var reconRepo = new ReconciliationRepository(_connectionFactory);

        Supplier sup = await supplierRepo.GetOrCreateByCanonicalNameAsync("示例链式供应商");
        long b1 = await batchRepo.CreateAsync(new ImportBatch { BatchNo = "CB1", BatchType = BatchType.Purchase, SourceFile = "1.xlsx", FileSha256 = "c1" });
        long b2 = await batchRepo.CreateAsync(new ImportBatch { BatchNo = "CB2", BatchType = BatchType.Purchase, SourceFile = "2.xlsx", FileSha256 = "c2" });

        var v = new PurchaseVoucher { DocNo = "PK-C-1", DocDate = new DateOnly(2026, 6, 1), SupplierId = sup.Id, FirstBatchId = b1 };
        var i = new PurchaseItem
        {
            ImportBatchId = b1, LineOrder = 1, SourceRowNo = 1, MaterialName = "零件A", Spec = "C-01",
            Quantity = 10m, BusinessKey = "PK-C-1||零件A|C-01", ContentFingerprint = "fp_c1"
        };
        await purchaseRepo.BulkInsertVouchersAndItemsAsync([(v, [i])]);

        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync();
        long itemId = await conn.ExecuteScalarAsync<long>("SELECT id FROM purchase_items WHERE business_key = 'PK-C-1||零件A|C-01';");

        await purchaseRepo.ApplyConflictOverwritesAsync([(itemId, new PurchaseItem
        {
            ImportBatchId = b2, MaterialName = "零件A", Spec = "C-01", Quantity = 20m, ContentFingerprint = "fp_c2"
        })]);

        Assert.False(await purchaseRepo.CanRevertBatchAsync(b1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => purchaseRepo.RevertBatchItemsAsync(b1));

        var s1 = new ReconciliationSession { SessionNo = "REC-S1", SupplierId = sup.Id, DateFrom = new DateOnly(2026, 6, 1), DateTo = new DateOnly(2026, 6, 15), SupplierFileName = "s1.xlsx", SupplierFileSha256 = "s1", Status = ReconciliationSessionStatus.Draft };
        var s2 = new ReconciliationSession { SessionNo = "REC-S2", SupplierId = sup.Id, DateFrom = new DateOnly(2026, 6, 1), DateTo = new DateOnly(2026, 6, 30), SupplierFileName = "s2.xlsx", SupplierFileSha256 = "s2", Status = ReconciliationSessionStatus.Draft };
        await reconRepo.SaveSessionAsync(s1, [new ReconciliationItem { MatchType = ReconcileMatchType.ExactKey, MatchStatus = ReconcileMatchStatus.Matched, PurchaseItemId = itemId }]);
        await reconRepo.SaveSessionAsync(s2, [new ReconciliationItem { MatchType = ReconcileMatchType.ExactKey, MatchStatus = ReconcileMatchStatus.Matched, PurchaseItemId = itemId }]);
        await reconRepo.ConfirmAndLockSessionAsync(s1.Id, [(itemId, ReconcileStatus.Matched, true)], new Dictionary<string, string>(), expectedSupplierId: sup.Id);
        await reconRepo.ConfirmAndLockSessionAsync(s2.Id, [(itemId, ReconcileStatus.Matched, true)], new Dictionary<string, string>(), expectedSupplierId: sup.Id);

        int unlocked = await reconRepo.UnconfirmAndUnlockSessionAsync(s2.Id);
        Assert.Equal(0, unlocked);
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT is_locked FROM purchase_items WHERE id = @Id;", new { Id = itemId }));
    }
}
