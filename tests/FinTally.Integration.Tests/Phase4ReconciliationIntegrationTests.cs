using ClosedXML.Excel;
using FinTally.Application.Models;
using FinTally.Application.Services;
using FinTally.Domain.Enums;
using FinTally.Infrastructure.Excel;
using FinTally.Infrastructure.Persistence;
using FinTally.Infrastructure.Persistence.Repositories;
using Microsoft.Data.Sqlite;

namespace FinTally.Integration.Tests;

public sealed class Phase4ReconciliationIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteDatabaseInitializer _initializer;
    private readonly SupplierRepository _supplierRepo;
    private readonly MaterialRepository _materialRepo;
    private readonly ImportBatchRepository _batchRepo;
    private readonly PurchaseRepository _purchaseRepo;
    private readonly ReconciliationRepository _reconcileRepo;
    private readonly AuditLogRepository _auditRepo;
    private readonly SettingsRepository _settingsRepo;
    private readonly SqliteBackupService _backupService;
    private readonly FormatABlockCodec _formatACodec;
    private readonly PurchaseImportService _purchaseImportService;
    private readonly MaterialImportService _materialImportService;
    private readonly AccountingService _accountingService;
    private readonly ReconciliationService _reconciliationService;

    public Phase4ReconciliationIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "FinTallyPhase4Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        var options = new DatabaseOptions
        {
            DatabasePath = Path.Combine(_tempDir, "fintally_p4.db"),
            BackupDirectory = Path.Combine(_tempDir, "backups"),
            MaxBackupRetentionCount = 10
        };

        _connectionFactory = new SqliteConnectionFactory(options);
        _initializer = new SqliteDatabaseInitializer(_connectionFactory);
        _supplierRepo = new SupplierRepository(_connectionFactory);
        _materialRepo = new MaterialRepository(_connectionFactory);
        _batchRepo = new ImportBatchRepository(_connectionFactory);
        _purchaseRepo = new PurchaseRepository(_connectionFactory);
        _reconcileRepo = new ReconciliationRepository(_connectionFactory);
        _auditRepo = new AuditLogRepository(_connectionFactory);
        _settingsRepo = new SettingsRepository(_connectionFactory);
        _backupService = new SqliteBackupService(_connectionFactory, options);
        _formatACodec = new FormatABlockCodec();

        _purchaseImportService = new PurchaseImportService(
            new ThirdPartyVoucherBlockParser(), _supplierRepo, _batchRepo, _purchaseRepo, _backupService, _settingsRepo, _auditRepo, _connectionFactory);
        _materialImportService = new MaterialImportService(
            new MaterialMasterParser(), _supplierRepo, _materialRepo, _batchRepo, _backupService, _settingsRepo, _auditRepo, _connectionFactory);
        _accountingService = new AccountingService(
            _purchaseRepo, _materialRepo, _formatACodec, new AccountingFlatExcelExporter(), new AuxiliaryExcelService(), _auditRepo);
        _reconciliationService = new ReconciliationService(
            _formatACodec, _supplierRepo, _purchaseRepo, _reconcileRepo, new ReconciliationReportExporter(), _backupService, _auditRepo);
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
    public async Task FullLifecycle_Import_Account_Reconcile_Export4Sheet_ConfirmLock_AndWriteBackInvoice()
    {
        await _initializer.InitializeAsync();

        // 1. 导入采购开单（3 条明细，发票号为空）
        string purchaseFile = Path.Combine(_tempDir, "p4_purchase.xlsx");
        CreatePurchaseFile(purchaseFile);
        PurchaseImportPreview pPreview = await _purchaseImportService.PreviewImportAsync(purchaseFile);
        PurchaseImportCommitResult pCommit = await _purchaseImportService.CommitImportAsync(pPreview);

        // 2. 导入物料表（含别名绑定）
        string materialFile = Path.Combine(_tempDir, "p4_material.xlsx");
        CreateMaterialFile(materialFile);
        MaterialImportPreview mPreview = await _materialImportService.PreviewImportAsync(materialFile);
        UnresolvedSupplierItem alias = Assert.Single(mPreview.UnresolvedSuppliers);
        await _materialImportService.CommitImportAsync(mPreview, new Dictionary<string, SupplierResolutionChoice>
        {
            [alias.RawAliasName] = new SupplierResolutionChoice(alias.RawAliasName, alias.SuggestedSupplierId, null)
        });

        // 3. 财务核算（3 条全部核算成功）
        AccountingRunSummary calcSummary = await _accountingService.RunCalculationAsync(new AccountingRunFilter());
        Assert.Equal(3, calcSummary.CalculatedCount);

        // 4. 构造供应商回传的格式 A 文件（带发票号 16269241）：
        //    行 1：完全一致（975.8750）
        //    行 2：价税合计尾差 +0.0050 元（2608.8175 vs 我方 2608.8125）-> 在 ±0.01 容差内
        //    行 3：数量不符（12 vs 我方 10）-> QtyDiff
        //    行 4：供应商多出 -> SupplierOnly
        string supplierFormatA = Path.Combine(_tempDir, "supplier_format_a.xlsx");
        await _formatACodec.ExportAsync(supplierFormatA,
        [
            new FormatAVoucherBlock(
                DocNo: "PK-2026-12-00008",
                DocDate: new DateOnly(2026, 12, 3),
                DocType: "估价冲回",
                SupplierName: "诸城市吉昶机械有限公司",
                InvoiceNo: "16269241",
                DeclaredGrossTotal: 975.8750m + 2608.8175m + 172.8000m + 50.0000m,
                Items:
                [
                    new FormatAItemRow(1, "公司仓库", "抱箍焊合", "SPEC-A", "件", 37m, 26.375m, 863.6062m, 0.13m, 112.2688m, 975.8750m, "PV-2026-04-00161", 2.620m, 2.500m, 10.55m, 0m),
                    new FormatAItemRow(2, "公司仓库", "抱箍焊合", "SPEC-A", "件", 100m, 26.088125m, 2308.6881m, 0.13m, 300.1294m, 2608.8175m, "PV-2026-08-00626", 2.345m, 2.500m, 11.125m, -0.155m),
                    new FormatAItemRow(3, "公司仓库", "等重焊合件", "SPEC-EQ", "件", 12m, 14.4m, 152.9204m, 0.09m, 19.8796m, 172.8000m, "PV-2026-05-00001", 1.440m, 1.440m, 10.00m, 0m),
                    new FormatAItemRow(4, "公司仓库", "多出支架", "SPEC-EXTRA", "件", 5m, 10m, 44.2478m, 0.13m, 5.7522m, 50.0000m, "PV-2026-09-00999", 1.000m, 1.000m, 10.00m, 0m)
                ])
        ]);

        // 5. 自动预检供应商格式 A 文件
        SupplierFileInspection inspection = await _reconciliationService.InspectSupplierFileAsync(supplierFormatA);
        Assert.Equal(1, inspection.VoucherCount);
        Assert.Equal(4, inspection.TotalItemCount);
        Assert.Equal("诸城市吉昶机械有限公司", inspection.MatchedSupplierCanonicalName);
        Assert.Equal(new DateOnly(2026, 12, 3), inspection.MinDocDate);

        // 6. 执行对账（开启 ±0.01 元尾差容差）
        ReconciliationRunOutcome outcome = await _reconciliationService.RunReconciliationAsync(new ReconciliationRunRequest(
            SupplierId: inspection.MatchedSupplierId!.Value,
            DateFrom: new DateOnly(2026, 12, 1),
            DateTo: new DateOnly(2026, 12, 31),
            SupplierFilePath: supplierFormatA,
            ToleranceAmount: 0.01m));

        Assert.Equal(3, outcome.Result.InternalCount);
        Assert.Equal(4, outcome.Result.SupplierCount);
        Assert.Equal(1, outcome.Result.MatchedCount);
        Assert.Equal(1, outcome.Result.ToleranceMatchedCount);
        Assert.Equal(2, outcome.Result.DiscrepancyCount);
        Assert.Equal(3728.6875m, outcome.Result.InternalGrossTotal);
        Assert.Equal(3807.4925m, outcome.Result.SupplierGrossTotal);
        Assert.Equal(78.8050m, outcome.Result.DiffGrossTotal);
        // 行 3 同时存在数量不符与税率不符（我方 13% vs 供应商 9%），差异说明中必须显式标注税率不符
        var eqLine = Assert.Single(outcome.Result.Lines, l => l.Spec == "SPEC-EQ");
        Assert.Contains("税率不符(我方 13% vs 供应商 9%)", eqLine.DiffSummary);

        // 7. 导出 4-Sheet 彩色差异报告并校验全部 4 个 Sheet 内容
        string reportPath = Path.Combine(_tempDir, "reconcile_4sheet_report.xlsx");
        await _reconciliationService.Export4SheetReportAsync(reportPath, outcome);

        using (var wb = new XLWorkbook(reportPath))
        {
            Assert.Equal(4, wb.Worksheets.Count);
            Assert.NotNull(wb.Worksheet("对账汇总表"));
            Assert.NotNull(wb.Worksheet("差异明细表"));
            Assert.NotNull(wb.Worksheet("按规格汇总对比表"));
            Assert.NotNull(wb.Worksheet("全量比对底稿"));

            // 差异明细表应含表头 + 2 条差异行（共 3 行）
            Assert.Equal(3, wb.Worksheet("差异明细表").RangeUsed()!.RowCount());
            // 全量底稿应含表头 + 4 条明细行（共 5 行）
            Assert.Equal(5, wb.Worksheet("全量比对底稿").RangeUsed()!.RowCount());
        }

        // 8. 确认核销锁定并自动回写单据发票号
        (int lockedItems, int invoicesWrittenBack) = await _reconciliationService.ConfirmAndLockSessionAsync(outcome);
        Assert.Equal(2, lockedItems);
        Assert.Equal(1, invoicesWrittenBack);
        Assert.Equal(ReconciliationSessionStatus.Confirmed, outcome.Session.Status);

        // 验证历史会话记录已更新为 Confirmed
        ReconciliationSessionSummaryView history = Assert.Single(await _reconciliationService.GetRecentSessionsAsync());
        Assert.Equal(ReconciliationSessionStatus.Confirmed, history.Status);

        // 验证发票号已回写到我方采购单据，且 2 条匹配行已锁定
        IReadOnlyList<PurchaseDetailView> afterLock = await _accountingService.QueryDetailsAsync(new PurchaseQueryFilter(Limit: 20));
        Assert.All(afterLock, d => Assert.Equal("16269241", d.InvoiceNo));
        Assert.Equal(2, afterLock.Count(d => d.IsLocked));

        // 验证锁定保护：已锁定批次不可撤销，重算自动跳过锁定记录！
        Assert.False(await _purchaseRepo.CanRevertBatchAsync(pCommit.BatchId));
        AccountingRunSummary recalcRun = await _accountingService.RunCalculationAsync(new AccountingRunFilter(IncludeAlreadyCalculated: true));
        Assert.Equal(2, recalcRun.SkippedLockedCount);
        Assert.Equal(1, recalcRun.CalculatedCount); // 仅未锁定的差异行被重算
    }

    private static void CreatePurchaseFile(string path)
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("Sheet1");

        ws.Cell(1, 6).Value = "采购开单";
        ws.Cell(2, 8).Value = "日期"; ws.Cell(2, 9).Value = "2026-12-03";
        ws.Cell(2, 10).Value = "单号"; ws.Cell(2, 11).Value = "PK-2026-12-00008";
        ws.Cell(4, 1).Value = "单据类型"; ws.Cell(4, 2).Value = "估价冲回";
        ws.Cell(4, 3).Value = "供应商"; ws.Cell(4, 4).Value = "诸城市吉昶机械有限公司";

        string[] headers = ["仓库名称", "货品名称", "规格", "单位", "数量", "引用单号", "送货重量"];
        for (int c = 0; c < headers.Length; c++) ws.Cell(6, c + 1).Value = headers[c];

        ws.Cell(7, 1).Value = "公司仓库"; ws.Cell(7, 2).Value = "抱箍焊合"; ws.Cell(7, 3).Value = "SPEC-A"; ws.Cell(7, 4).Value = "件"; ws.Cell(7, 5).Value = 37m; ws.Cell(7, 6).Value = "PV-2026-04-00161"; ws.Cell(7, 7).Value = 2.620m;
        ws.Cell(8, 1).Value = "公司仓库"; ws.Cell(8, 2).Value = "抱箍焊合"; ws.Cell(8, 3).Value = "SPEC-A"; ws.Cell(8, 4).Value = "件"; ws.Cell(8, 5).Value = 100m; ws.Cell(8, 6).Value = "PV-2026-08-00626"; ws.Cell(8, 7).Value = 2.345m;
        ws.Cell(9, 1).Value = "公司仓库"; ws.Cell(9, 2).Value = "等重焊合件"; ws.Cell(9, 3).Value = "SPEC-EQ"; ws.Cell(9, 4).Value = "件"; ws.Cell(9, 5).Value = 10m; ws.Cell(9, 6).Value = "PV-2026-05-00001"; ws.Cell(9, 7).Value = 1.440m;
        ws.Cell(10, 1).Value = "合计"; ws.Cell(10, 5).Value = 147m;

        wb.SaveAs(path);
    }

    private static void CreateMaterialFile(string path)
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("Sheet1");

        string[] headers = ["供应商", "货品名称", "规格型号", "图纸重量/kg", "批准价格元/kg", "起始日期", "终止日期", "税率"];
        for (int c = 0; c < headers.Length; c++) ws.Cell(1, c + 1).Value = headers[c];

        ws.Cell(2, 1).Value = "吉昶机械"; ws.Cell(2, 2).Value = "抱箍焊合"; ws.Cell(2, 3).Value = "SPEC-A"; ws.Cell(2, 4).Value = 2.500m; ws.Cell(2, 5).Value = 10.55m; ws.Cell(2, 6).Value = "2026/01/01"; ws.Cell(2, 7).Value = "2026/06/30"; ws.Cell(2, 8).Value = "13%";
        ws.Cell(3, 1).Value = "吉昶机械"; ws.Cell(3, 2).Value = "抱箍焊合"; ws.Cell(3, 3).Value = "SPEC-A"; ws.Cell(3, 4).Value = 2.500m; ws.Cell(3, 5).Value = 11.125m; ws.Cell(3, 6).Value = "2026/07/01"; ws.Cell(3, 7).Value = "2026/12/31"; ws.Cell(3, 8).Value = "13%";
        ws.Cell(4, 1).Value = "吉昶机械"; ws.Cell(4, 2).Value = "等重焊合件"; ws.Cell(4, 3).Value = "SPEC-EQ"; ws.Cell(4, 4).Value = 1.440m; ws.Cell(4, 5).Value = 10.00m; ws.Cell(4, 6).Value = "2026/01/01"; ws.Cell(4, 7).Value = "2026/12/31"; ws.Cell(4, 8).Value = "13%";

        wb.SaveAs(path);
    }
}
