using FinTally.Application.Models;
using FinTally.Application.Services;
using FinTally.Domain.Engines;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;
using FinTally.Infrastructure.Excel;
using FinTally.Infrastructure.Persistence;
using FinTally.Infrastructure.Persistence.Repositories;
using Microsoft.Data.Sqlite;

namespace FinTally.Integration.Tests;

public sealed class MaterialPriceTrendIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteDatabaseInitializer _initializer;
    private readonly SupplierRepository _supplierRepo;
    private readonly MaterialRepository _materialRepo;
    private readonly ImportBatchRepository _batchRepo;
    private readonly PurchaseRepository _purchaseRepo;
    private readonly AuditLogRepository _auditRepo;
    private readonly AccountingService _accountingService;
    private readonly MaterialPriceTrendService _trendService;

    public MaterialPriceTrendIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "FinTallyPriceTrendTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        var options = new DatabaseOptions
        {
            DatabasePath = Path.Combine(_tempDir, "fintally_trend.db"),
            BackupDirectory = Path.Combine(_tempDir, "backups"),
            MaxBackupRetentionCount = 5
        };

        _connectionFactory = new SqliteConnectionFactory(options);
        _initializer = new SqliteDatabaseInitializer(_connectionFactory);
        _supplierRepo = new SupplierRepository(_connectionFactory);
        _materialRepo = new MaterialRepository(_connectionFactory);
        _batchRepo = new ImportBatchRepository(_connectionFactory);
        _purchaseRepo = new PurchaseRepository(_connectionFactory);
        _auditRepo = new AuditLogRepository(_connectionFactory);

        _accountingService = new AccountingService(
            _purchaseRepo,
            _materialRepo,
            new FormatABlockCodec(),
            new AccountingFlatExcelExporter(),
            new AuxiliaryExcelService(),
            _auditRepo);

        _trendService = new MaterialPriceTrendService(_materialRepo, _purchaseRepo);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task EndToEnd_MaterialPriceTrendService_HydratesMultiSupplierRules_AndActualSettlementScatterPoints()
    {
        await _initializer.InitializeAsync();

        Supplier supA = await _supplierRepo.GetOrCreateByCanonicalNameAsync("盛祥机械有限公司");
        Supplier supB = await _supplierRepo.GetOrCreateByCanonicalNameAsync("宏达精密制造有限公司");
        Material mat = await _materialRepo.GetOrCreateAsync("GMV-TREND-01", "精密端盖", "件");

        // 插入多供应商、双计价方式、跨期阶跃、长期有效、作废与待批价格规则
        await _materialRepo.InsertPriceRulesBatchAsync(
        [
            new MaterialPriceRule
            {
                SupplierId = supA.Id,
                MaterialId = mat.Id,
                RawSpecText = "GMV-TREND-01",
                PricingMode = PricingMode.WeightCappedKg,
                DrawingWeight = 2.0m,
                UnitPrice = 10.0m,
                TaxRate = 0.13m,
                EffectiveFrom = new DateOnly(2026, 1, 1),
                EffectiveTo = new DateOnly(2026, 3, 31),
                PriceRemark = "Q1公斤价"
            },
            new MaterialPriceRule
            {
                SupplierId = supA.Id,
                MaterialId = mat.Id,
                RawSpecText = "GMV-TREND-01",
                PricingMode = PricingMode.WeightCappedKg,
                DrawingWeight = 2.0m,
                UnitPrice = 11.5m,
                TaxRate = 0.13m,
                EffectiveFrom = new DateOnly(2026, 4, 1),
                EffectiveTo = new DateOnly(9999, 12, 31),
                PriceRemark = "Q2起调价长期有效"
            },
            new MaterialPriceRule
            {
                SupplierId = supA.Id,
                MaterialId = mat.Id,
                RawSpecText = "GMV-TREND-01/作废",
                PricingMode = PricingMode.WeightCappedKg,
                DrawingWeight = 2.0m,
                UnitPrice = 9.0m,
                TaxRate = 0.13m,
                EffectiveFrom = new DateOnly(2026, 1, 1),
                EffectiveTo = new DateOnly(2026, 1, 31),
                IsVoided = true,
                PriceRemark = "旧作废报价"
            },
            new MaterialPriceRule
            {
                SupplierId = supB.Id,
                MaterialId = mat.Id,
                RawSpecText = "GMV-TREND-01",
                PricingMode = PricingMode.FixedUnitPrice,
                DrawingWeight = 0m,
                UnitPrice = 21.8m,
                TaxRate = 0.03m,
                EffectiveFrom = new DateOnly(2026, 2, 1),
                EffectiveTo = new DateOnly(2026, 6, 30),
                PriceRemark = "按件固定含税"
            },
            new MaterialPriceRule
            {
                SupplierId = supB.Id,
                MaterialId = mat.Id,
                RawSpecText = "GMV-TREND-01",
                PricingMode = PricingMode.FixedUnitPrice,
                DrawingWeight = 0m,
                UnitPrice = null,
                TaxRate = 0.03m,
                EffectiveFrom = new DateOnly(2026, 7, 1),
                EffectiveTo = new DateOnly(2026, 12, 31),
                PriceRemark = "下半年待批"
            }
        ]);

        // 导入采购单并执行真实财务核算（生成偏轻、超重封顶、按件固定 3 笔历史结算）
        long batchId = await _batchRepo.CreateAsync(new ImportBatch
        {
            BatchNo = "IMP-TREND-TEST-01",
            BatchType = BatchType.Purchase,
            SourceFile = "trend_test.xlsx",
            FileSha256 = "trend_sha_01",
            VoucherCount = 2,
            TotalRows = 3,
            InsertedRows = 3,
            Status = BatchStatus.Active
        });

        await _purchaseRepo.BulkInsertVouchersAndItemsAsync(
        [
            (
                new PurchaseVoucher
                {
                    DocNo = "CG-202603-001",
                    DocDate = new DateOnly(2026, 3, 12),
                    SupplierId = supA.Id,
                    FirstBatchId = batchId
                },
                [
                    // 偏轻：送货 1.85kg < 图重 2.0kg -> 实际单件含税 1.85 * 10 = 18.50
                    new PurchaseItem
                    {
                        ImportBatchId = batchId,
                        LineOrder = 1,
                        SourceRowNo = 10,
                        MaterialName = "精密端盖",
                        Spec = "GMV-TREND-01",
                        Unit = "件",
                        Quantity = 10m,
                        DeliveryWeight = 1.85m,
                        PricingMode = PricingMode.WeightCappedKg,
                        RefDocNo = "2026-03-A",
                        RefYearMonth = "2026-03",
                        BusinessKey = "CG-202603-001|2026-03-A|精密端盖|GMV-TREND-01",
                        ContentFingerprint = "FP1"
                    },
                    // 超重封顶：送货 2.30kg > 图重 2.0kg -> 实际单件含税 2.0 * 11.5 = 23.00
                    new PurchaseItem
                    {
                        ImportBatchId = batchId,
                        LineOrder = 2,
                        SourceRowNo = 11,
                        MaterialName = "精密端盖",
                        Spec = "GMV-TREND-01",
                        Unit = "件",
                        Quantity = 5m,
                        DeliveryWeight = 2.30m,
                        PricingMode = PricingMode.WeightCappedKg,
                        RefDocNo = "2026-04-A",
                        RefYearMonth = "2026-04",
                        BusinessKey = "CG-202603-001|2026-04-A|精密端盖|GMV-TREND-01",
                        ContentFingerprint = "FP2"
                    }
                ]
            ),
            (
                new PurchaseVoucher
                {
                    DocNo = "CG-202605-002",
                    DocDate = new DateOnly(2026, 5, 20),
                    SupplierId = supB.Id,
                    FirstBatchId = batchId
                },
                [
                    // 按件固定：单件含税 21.80
                    new PurchaseItem
                    {
                        ImportBatchId = batchId,
                        LineOrder = 1,
                        SourceRowNo = 20,
                        MaterialName = "精密端盖",
                        Spec = "GMV-TREND-01",
                        Unit = "件",
                        Quantity = 8m,
                        DeliveryWeight = null,
                        PricingMode = PricingMode.FixedUnitPrice,
                        RefDocNo = "2026-05-B",
                        RefYearMonth = "2026-05",
                        BusinessKey = "CG-202605-002|2026-05-B|精密端盖|GMV-TREND-01",
                        ContentFingerprint = "FP3"
                    }
                ]
            )
        ]);

        AccountingRunSummary calcSummary = await _accountingService.RunCalculationAsync(new AccountingRunFilter());
        Assert.Equal(3, calcSummary.CalculatedCount);
        Assert.Equal(1, calcSummary.OverweightCappedCount);

        // 验证目录与完整数据集加载
        IReadOnlyList<MaterialCatalogItem> catalog = await _trendService.ListMaterialCatalogAsync();
        MaterialCatalogItem catItem = Assert.Single(catalog);
        Assert.Equal(mat.Id, catItem.MaterialId);
        Assert.Equal(2, catItem.SupplierCount);
        Assert.Equal(4, catItem.ActiveRuleCount); // 5 条总规则中 1 条已作废

        MaterialPriceTrendDataset? dataset = await _trendService.LoadDatasetAsync(mat.Id);
        Assert.NotNull(dataset);
        Assert.Equal(5, dataset!.Rules.Count);
        Assert.Equal(3, dataset.Settlements.Count);

        // 1. 单件基准含税价 + 散点叠加
        MaterialPriceTrendModel grossTrend = _trendService.BuildTrend(
            dataset,
            new MaterialPriceTrendBuildOptions(
                Metric: PriceTrendMetric.UnitGrossPrice,
                IncludeVoided: true,
                IncludeSettlementScatter: true,
                ReferenceToday: new DateOnly(2026, 5, 25)));

        Assert.Equal(2, grossTrend.Series.Count);
        Assert.Equal(3, grossTrend.Summary.SettlementPointCount);
        Assert.Equal(1, grossTrend.Summary.UnderweightSettlementCount);
        Assert.Equal(1, grossTrend.Summary.OverweightCappedSettlementCount);
        Assert.Equal(1, grossTrend.Summary.PendingRuleCount);

        // 2026-05-25 当日：宏达精密 21.80 < 盛祥机械 23.00
        Assert.Equal("宏达精密制造有限公司", grossTrend.Summary.CurrentLowestSupplierName);
        Assert.Equal(21.8m, grossTrend.Summary.CurrentLowestPrice);

        SupplierPriceTrendSeries supASeries = grossTrend.Series.Single(s => s.SupplierId == supA.Id);
        Assert.Equal(2, supASeries.ActiveSegments.Count);
        Assert.Single(supASeries.VoidedSegments);
        Assert.Single(supASeries.StepTransitions);
        Assert.True(supASeries.ActiveSegments[1].IsOpenEnded);
        Assert.Equal(18.5m, supASeries.SettlementPoints.Single(p => p.DeviationKind == SettlementDeviationKind.UnderweightDiscount).PlotPrice);
        Assert.Equal(23.0m, supASeries.SettlementPoints.Single(p => p.DeviationKind == SettlementDeviationKind.OverweightCapped).PlotPrice);

        // 2. 单件基准未税价：2026-05-25 盛祥 23/1.13=20.353982 < 宏达 21.8/1.03=21.165049
        MaterialPriceTrendModel netTrend = _trendService.BuildTrend(
            dataset,
            new MaterialPriceTrendBuildOptions(
                Metric: PriceTrendMetric.UnitNetPrice,
                IncludeSettlementScatter: true,
                ReferenceToday: new DateOnly(2026, 5, 25)));

        Assert.Equal("盛祥机械有限公司", netTrend.Summary.CurrentLowestSupplierName);
        Assert.Equal(FinanceMath.RoundMetric(23.0m / 1.13m), netTrend.Summary.CurrentLowestPrice);

        // 3. 原始公斤含税价：仅盛祥按公斤规则，隐藏散点
        MaterialPriceTrendModel kgTrend = _trendService.BuildTrend(
            dataset,
            new MaterialPriceTrendBuildOptions(
                Metric: PriceTrendMetric.RawKgGrossPrice,
                IncludeSettlementScatter: true,
                ReferenceToday: new DateOnly(2026, 5, 25)));

        Assert.Single(kgTrend.Series);
        Assert.Equal(0, kgTrend.Summary.SettlementPointCount);
        Assert.Equal(2, kgTrend.Summary.ExcludedFixedModeRuleCount); // 宏达 2 条未作废按件规则（1有效+1待批）
        Assert.NotNull(kgTrend.Summary.ScatterHiddenReason);
    }
}
