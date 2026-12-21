using Dapper;
using FinTally.Application.Models;
using FinTally.Application.Services;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;
using FinTally.Infrastructure.Persistence;
using FinTally.Infrastructure.Persistence.Repositories;
using Microsoft.Data.Sqlite;

namespace FinTally.Integration.Tests;

public sealed class SystemMaintenanceIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DatabaseOptions _options;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteDatabaseInitializer _initializer;
    private readonly SqliteBackupService _backupService;
    private readonly SystemMaintenanceRepository _maintenanceRepo;
    private readonly SystemMaintenanceService _maintenanceService;

    public SystemMaintenanceIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "FinTallySysMaintTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        _options = new DatabaseOptions
        {
            DatabasePath = Path.Combine(_tempDir, "fintally_sysmaint.db"),
            BackupDirectory = Path.Combine(_tempDir, "backups"),
            MaxBackupRetentionCount = 10,
            ProtectBackupFilesReadOnly = true
        };

        _connectionFactory = new SqliteConnectionFactory(_options);
        _initializer = new SqliteDatabaseInitializer(_connectionFactory);
        _backupService = new SqliteBackupService(_connectionFactory, _options);
        _maintenanceRepo = new SystemMaintenanceRepository(_connectionFactory);
        _maintenanceService = new SystemMaintenanceService(_maintenanceRepo, _backupService);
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

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("我要清空全部数据")]
    [InlineData("我要清空系统的全部数据,一切责任由我本人承担")] // 英文半角逗号
    [InlineData(" 我要清空系统的全部数据，一切责任由我本人承担")] // 首部空格
    [InlineData("我要清空系统的全部数据，一切责任由我本人承担 ")] // 尾部空格
    [InlineData("我要清空系统的全部数据，一切责任由我本人承担。")] // 多余句号
    public async Task ClearAllDataAsync_RejectsNonExactConfirmationPhrase_WithoutModifyingDataOrCreatingBackup(string invalidInput)
    {
        await _initializer.InitializeAsync();

        var supplierRepo = new SupplierRepository(_connectionFactory);
        await supplierRepo.GetOrCreateByCanonicalNameAsync("诸城市盛祥机械有限公司");

        Assert.False(SystemMaintenanceService.IsValidClearAllConfirmationPhrase(invalidInput));
        await Assert.ThrowsAsync<ArgumentException>(() => _maintenanceService.ClearAllDataAsync(invalidInput));

        SystemDataStatistics stats = await _maintenanceService.GetDataStatisticsAsync();
        Assert.Equal(1, stats.SupplierCount);
        Assert.Empty(_backupService.ListBackups());
    }

    [Fact]
    public async Task ClearAllDataAsync_WithExactPhrase_ClearsAllTablesIncludingLockedAndFts_PreservesSettings_AndSupportsReimportAndRestore()
    {
        await _initializer.InitializeAsync();

        var supplierRepo = new SupplierRepository(_connectionFactory);
        var materialRepo = new MaterialRepository(_connectionFactory);
        var batchRepo = new ImportBatchRepository(_connectionFactory);
        var purchaseRepo = new PurchaseRepository(_connectionFactory);
        var reconRepo = new ReconciliationRepository(_connectionFactory);
        var auditRepo = new AuditLogRepository(_connectionFactory);
        var settingsRepo = new SettingsRepository(_connectionFactory);

        // 1. 自定义系统参数（验证清空后原样保留）
        await settingsRepo.SetAsync(AppSettingKeys.ToleranceAmountScaled4, "500");
        await settingsRepo.SetAsync(AppSettingKeys.MaxBackupRetention, "45");
        await settingsRepo.SetAsync(AppSettingKeys.MinimizeToTrayOnClose, "false");

        // 2. 写入全链路业务数据（覆盖全部 12 张业务/日志表，含已核销锁定记录与冲突快照）
        Supplier supplier = await supplierRepo.GetOrCreateByCanonicalNameAsync("诸城市吉昶机械有限公司");
        await supplierRepo.AddAliasAsync(supplier.Id, "吉昶机械");
        Material material = await materialRepo.GetOrCreateAsync("RGV3306010006", "抱箍焊合");

        long matBatchId = await batchRepo.CreateAsync(new ImportBatch
        {
            BatchNo = "IMP-M-20261221-001",
            BatchType = BatchType.Material,
            SourceFile = "mat.xlsx",
            FileSha256 = "sha_mat_clear_001",
            TotalRows = 1,
            InsertedRows = 1
        });

        await materialRepo.InsertPriceRulesBatchAsync(
        [
            new MaterialPriceRule
            {
                SourceSeqNo = "1",
                SupplierId = supplier.Id,
                MaterialId = material.Id,
                RawSpecText = "RGV3306010006",
                PricingMode = PricingMode.WeightCappedKg,
                DrawingWeight = 2.500m,
                UnitPrice = 10.00m,
                TaxRate = 0.13m,
                EffectiveFrom = new DateOnly(2026, 1, 1),
                EffectiveTo = new DateOnly(2026, 12, 31),
                ImportBatchId = matBatchId
            }
        ]);
        MaterialPriceRule rule = Assert.Single(await materialRepo.GetActivePriceRulesAsync(supplier.Id));

        long pBatchId1 = await batchRepo.CreateAsync(new ImportBatch
        {
            BatchNo = "IMP-P-20261221-001",
            BatchType = BatchType.Purchase,
            SourceFile = "purchase1.xlsx",
            FileSha256 = "sha_pur_clear_001",
            VoucherCount = 1,
            TotalRows = 1,
            InsertedRows = 1
        });

        string bizKey = TextNormalizer.BuildPurchaseBusinessKey("PK-2026-12-00001", "PV-2026-04-00001", "抱箍焊合", "RGV3306010006");
        var voucher = new PurchaseVoucher
        {
            DocNo = "PK-2026-12-00001",
            DocDate = new DateOnly(2026, 12, 10),
            DocType = "采购入库",
            SupplierId = supplier.Id,
            FirstBatchId = pBatchId1
        };
        var item = new PurchaseItem
        {
            ImportBatchId = pBatchId1,
            LineOrder = 1,
            SourceRowNo = 5,
            WarehouseName = "主仓库",
            MaterialName = "抱箍焊合",
            Spec = "RGV3306010006",
            Unit = "件",
            Quantity = 10m,
            DeliveryWeight = 2.400m,
            RefDocNo = "PV-2026-04-00001",
            RefYearMonth = "2026-04",
            BusinessKey = bizKey,
            ContentFingerprint = "fp_clear_1"
        };
        await purchaseRepo.BulkInsertVouchersAndItemsAsync([(voucher, [item])]);

        PurchaseDetailView inserted = Assert.Single(await purchaseRepo.QueryDetailsAsync(new PurchaseQueryFilter(Keyword: "抱箍焊")));

        // 写入一条冲突覆盖历史快照
        long pBatchId2 = await batchRepo.CreateAsync(new ImportBatch
        {
            BatchNo = "IMP-P-20261221-002",
            BatchType = BatchType.Purchase,
            SourceFile = "purchase2.xlsx",
            FileSha256 = "sha_pur_clear_002",
            VoucherCount = 1,
            TotalRows = 1,
            UpdatedRows = 1
        });
        await purchaseRepo.ApplyConflictOverwritesAsync(
        [
            (inserted.PurchaseItemId, new PurchaseItem
            {
                ImportBatchId = pBatchId2,
                WarehouseName = "主仓库",
                Unit = "件",
                Quantity = 12m,
                DeliveryWeight = 2.400m,
                RefYearMonth = "2026-04",
                ContentFingerprint = "fp_clear_2"
            })
        ]);

        // 写入核算结果（验证价税守恒）
        decimal gross = FinanceMath.RoundAmount(12m * 2.400m * 10.00m); // 288.0000
        decimal net = FinanceMath.RoundAmount(gross / 1.13m);
        decimal tax = FinanceMath.RoundAmount(gross - net);
        Assert.Equal(gross, net + tax);

        await purchaseRepo.SaveCalculationsBatchAsync(
        [
            (inserted.PurchaseItemId, CalcStatus.Calculated, new PurchaseCalculation
            {
                PurchaseItemId = inserted.PurchaseItemId,
                PriceRuleId = rule.Id,
                PriceMatchSource = PriceMatchSource.RefDocMonth,
                PriceMatchKey = "2026-04",
                AppliedPricingMode = PricingMode.WeightCappedKg,
                AppliedDrawingWeight = 2.500m,
                BillableUnitWeight = 2.400m,
                UnitWeightDeviation = -0.100m,
                IsOverweightCapped = false,
                AppliedUnitPrice = 10.00m,
                ComputedUnitPriceExact = "24",
                AppliedTaxRate = 0.13m,
                NetAmount = net,
                TaxAmount = tax,
                GrossAmount = gross
            })
        ]);

        // 写入对账会话并确认核销锁定（is_locked = 1）
        long sessionId = await reconRepo.SaveSessionAsync(
            new ReconciliationSession
            {
                SessionNo = "REC-20261221-001",
                SupplierId = supplier.Id,
                DateFrom = new DateOnly(2026, 12, 1),
                DateTo = new DateOnly(2026, 12, 31),
                SupplierFileName = "supplier_recon.xlsx",
                SupplierFileSha256 = "sha_rec_001",
                ToleranceAmount = 0m,
                InternalCount = 1,
                SupplierCount = 1,
                MatchedCount = 1,
                ToleranceMatchedCount = 0,
                DiscrepancyCount = 0,
                InternalGrossTotal = gross,
                SupplierGrossTotal = gross,
                DiffGrossTotal = 0m,
                Status = ReconciliationSessionStatus.Draft
            },
            [
                new ReconciliationItem
                {
                    MatchType = ReconcileMatchType.ExactKey,
                    MatchStatus = ReconcileMatchStatus.Matched,
                    PurchaseItemId = inserted.PurchaseItemId,
                    SupplierRowNo = 5,
                    BusinessKey = bizKey,
                    DocNo = "PK-2026-12-00001",
                    RefDocNo = "PV-2026-04-00001",
                    MaterialName = "抱箍焊合",
                    Spec = "RGV3306010006",
                    InternalQty = 12m,
                    SupplierQty = 12m,
                    InternalWeight = 2.400m,
                    SupplierWeight = 2.400m,
                    InternalGross = gross,
                    SupplierGross = gross,
                    DiffGross = 0m
                }
            ]);

        await reconRepo.ConfirmAndLockSessionAsync(
            sessionId,
            [(inserted.PurchaseItemId, ReconcileStatus.Matched, true)],
            new Dictionary<string, string> { ["PK-2026-12-00001"] = "INV-998877" });

        await auditRepo.AppendAsync("IMPORT_PURCHASE", "IMP-P-20261221-001", "历史测试导入日志");

        // 3. 验证清空前统计准确包含锁定记录
        SystemDataStatistics beforeStats = await _maintenanceService.GetDataStatisticsAsync();
        Assert.Equal(1, beforeStats.SupplierCount);
        Assert.Equal(1, beforeStats.SupplierAliasCount);
        Assert.Equal(1, beforeStats.MaterialCount);
        Assert.Equal(1, beforeStats.PriceRuleCount);
        Assert.Equal(3, beforeStats.ImportBatchCount);
        Assert.Equal(1, beforeStats.VoucherCount);
        Assert.Equal(1, beforeStats.PurchaseItemCount);
        Assert.Equal(1, beforeStats.LockedPurchaseItemCount);
        Assert.Equal(1, beforeStats.CalculationCount);
        Assert.Equal(1, beforeStats.ReconciliationSessionCount);
        Assert.Equal(1, beforeStats.ReconciliationItemCount);
        Assert.Equal(1, beforeStats.AuditLogCount);

        // 4. 执行清空全部数据（严格输入规定声明）
        const string requiredPhrase = "我要清空系统的全部数据，一切责任由我本人承担";
        Assert.True(SystemMaintenanceService.IsValidClearAllConfirmationPhrase(requiredPhrase));

        ClearAllDataResult clearResult = await _maintenanceService.ClearAllDataAsync(requiredPhrase);
        Assert.Equal(beforeStats, clearResult.ClearedStatistics);
        Assert.True(File.Exists(clearResult.SafetyBackup.FilePath));
        Assert.Contains(SystemMaintenanceService.PreClearBackupReason, clearResult.SafetyBackup.FileName, StringComparison.Ordinal);

        // 5. 校验全部业务表归零、FTS5 与触发器完整、审计日志仅剩 1 条清空记录、系统设置完整保留
        SystemDataStatistics afterStats = await _maintenanceService.GetDataStatisticsAsync();
        Assert.Equal(0, afterStats.SupplierCount);
        Assert.Equal(0, afterStats.SupplierAliasCount);
        Assert.Equal(0, afterStats.MaterialCount);
        Assert.Equal(0, afterStats.PriceRuleCount);
        Assert.Equal(0, afterStats.ImportBatchCount);
        Assert.Equal(0, afterStats.VoucherCount);
        Assert.Equal(0, afterStats.PurchaseItemCount);
        Assert.Equal(0, afterStats.LockedPurchaseItemCount);
        Assert.Equal(0, afterStats.CalculationCount);
        Assert.Equal(0, afterStats.ReconciliationSessionCount);
        Assert.Equal(0, afterStats.ReconciliationItemCount);
        Assert.Equal(1, afterStats.AuditLogCount);

        IReadOnlyList<AuditLog> logs = await auditRepo.GetRecentAsync(10);
        AuditLog clearLog = Assert.Single(logs);
        Assert.Equal("SYSTEM_CLEAR_ALL_DATA", clearLog.ActionType);
        Assert.Equal(clearResult.SafetyBackup.FileName, clearLog.TargetRef);
        Assert.Contains(clearResult.SafetyBackup.FileName, clearLog.Summary);

        // 系统参数原样保留
        IReadOnlyDictionary<string, string> preservedSettings = await settingsRepo.GetAllAsync();
        Assert.Equal("500", preservedSettings[AppSettingKeys.ToleranceAmountScaled4]);
        Assert.Equal("45", preservedSettings[AppSettingKeys.MaxBackupRetention]);
        Assert.Equal("false", preservedSettings[AppSettingKeys.MinimizeToTrayOnClose]);

        // 数据库完整性、外键、WAL 模式、FTS5 与删除触发器均完好
        await using (SqliteConnection conn = await _connectionFactory.OpenConnectionAsync())
        {
            Assert.Equal("ok", await conn.ExecuteScalarAsync<string>("PRAGMA integrity_check;"));
            Assert.Empty(await conn.QueryAsync("PRAGMA foreign_key_check;"));
            Assert.Equal("wal", (await conn.ExecuteScalarAsync<string>("PRAGMA journal_mode;"))?.ToLowerInvariant());
            Assert.Equal(0, await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM purchase_item_revisions;"));
            Assert.Equal(0, await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM purchase_items_fts;"));
            await conn.ExecuteAsync("INSERT INTO purchase_items_fts(purchase_items_fts) VALUES('integrity-check');");

            long triggerExists = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger' AND name = 'trg_purchase_items_fts_ad';");
            Assert.Equal(1, triggerExists);
        }

        // 6. 验证清空后可正常重建数据（自增 ID 从 1 起步，FTS5 检索与删除触发器工作正常）
        Supplier newSup = await supplierRepo.GetOrCreateByCanonicalNameAsync("新账套测试供应商");
        Assert.Equal(1, newSup.Id);

        long newBatchId = await batchRepo.CreateAsync(new ImportBatch
        {
            BatchNo = "IMP-P-20261221-NEW",
            BatchType = BatchType.Purchase,
            SourceFile = "fresh.xlsx",
            FileSha256 = "sha_fresh_001",
            VoucherCount = 1,
            TotalRows = 1,
            InsertedRows = 1
        });
        await purchaseRepo.BulkInsertVouchersAndItemsAsync(
        [
            (new PurchaseVoucher
            {
                DocNo = "PK-2026-12-90001",
                DocDate = new DateOnly(2026, 12, 21),
                SupplierId = newSup.Id,
                FirstBatchId = newBatchId
            },
            [
                new PurchaseItem
                {
                    ImportBatchId = newBatchId,
                    LineOrder = 1,
                    SourceRowNo = 1,
                    MaterialName = "全新联轴器组件",
                    Spec = "NEW-SPEC-001",
                    Unit = "套",
                    Quantity = 5m,
                    RefDocNo = "PV-2026-12-90001",
                    RefYearMonth = "2026-12",
                    BusinessKey = TextNormalizer.BuildPurchaseBusinessKey("PK-2026-12-90001", "PV-2026-12-90001", "全新联轴器组件", "NEW-SPEC-001"),
                    ContentFingerprint = "fp_fresh_1"
                }
            ])
        ]);

        IReadOnlyList<PurchaseDetailView> foundNew = await purchaseRepo.QueryDetailsAsync(new PurchaseQueryFilter(Keyword: "联轴器"));
        Assert.Single(foundNew);

        // 7. 验证清空前自动创建的安全热备份可完整恢复原账套（含原锁定记录）
        await _backupService.RestoreFromBackupAsync(clearResult.SafetyBackup.FilePath);
        SystemDataStatistics restoredStats = await _maintenanceService.GetDataStatisticsAsync();
        Assert.Equal(1, restoredStats.SupplierCount);
        Assert.Equal(1, restoredStats.PurchaseItemCount);
        Assert.Equal(1, restoredStats.LockedPurchaseItemCount);
        Assert.Equal(1, restoredStats.ReconciliationSessionCount);
    }

    [Fact]
    public async Task ClearAllDataAsync_OnEmptyDatabase_SucceedsIdempotently()
    {
        await _initializer.InitializeAsync();

        ClearAllDataResult result = await _maintenanceService.ClearAllDataAsync(
            SystemMaintenanceService.RequiredClearAllConfirmationPhrase);

        Assert.Equal(0, result.ClearedStatistics.TotalBusinessRecords);
        Assert.True(File.Exists(result.SafetyBackup.FilePath));

        SystemDataStatistics after = await _maintenanceService.GetDataStatisticsAsync();
        Assert.Equal(0, after.PurchaseItemCount);
        Assert.Equal(1, after.AuditLogCount);
    }
}
