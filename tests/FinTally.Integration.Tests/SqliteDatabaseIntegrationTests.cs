using System.Diagnostics;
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
        Supplier full = await supplierRepo.GetOrCreateByCanonicalNameAsync("诸城市盛祥机械有限公司");
        await supplierRepo.AddAliasAsync(full.Id, "盛祥机械");

        Supplier? resolved = await supplierRepo.FindByNameOrAliasAsync("  盛祥机械 ");
        Assert.NotNull(resolved);
        Assert.Equal(full.Id, resolved!.Id);
        Assert.Equal("诸城市盛祥机械有限公司", resolved.CanonicalName);
    }

    [Fact]
    public async Task EndToEnd_PurchaseCalculationPersistence_UniqueKey_AndBatchRevert()
    {
        await _initializer.InitializeAsync();

        var supplierRepo = new SupplierRepository(_connectionFactory);
        var materialRepo = new MaterialRepository(_connectionFactory);
        var batchRepo = new ImportBatchRepository(_connectionFactory);
        var purchaseRepo = new PurchaseRepository(_connectionFactory);

        Supplier supplier = await supplierRepo.GetOrCreateByCanonicalNameAsync("诸城市吉昶机械有限公司");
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
        Assert.Equal(975.8750m, detailAfter.GrossAmount);
        Assert.Equal(863.6062m, detailAfter.NetAmount);
        Assert.Equal(112.2688m, detailAfter.TaxAmount);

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
                DrawingWeight = 2.500m,
                UnitPrice = 11.125m,
                TaxRate = 0.13m,
                EffectiveFrom = new DateOnly(2026, 1, 1),
                EffectiveTo = new DateOnly(2026, 12, 31),
                ImportBatchId = matBatchId
            }
        ]);
        long ruleId = (await materialRepo.GetActivePriceRulesAsync(supplier.Id))[0].Id;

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
                    Quantity = 100.0001m, // 故意包含 4 位小数检验定点聚合零漂移
                    DeliveryWeight = 2.345m,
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
        Assert.Equal(totalRows * 100.0001m, totals.TotalQuantity); // 10,000,010.000000 精确无浮点漂移！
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
}
