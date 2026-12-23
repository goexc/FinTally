using ClosedXML.Excel;
using FinTally.Application.Models;
using FinTally.Application.Services;
using FinTally.Domain.Enums;
using FinTally.Infrastructure.Excel;
using FinTally.Infrastructure.Persistence;
using FinTally.Infrastructure.Persistence.Repositories;
using Microsoft.Data.Sqlite;

namespace FinTally.Integration.Tests;

public sealed class Phase3AccountingIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteDatabaseInitializer _initializer;
    private readonly SupplierRepository _supplierRepo;
    private readonly MaterialRepository _materialRepo;
    private readonly ImportBatchRepository _batchRepo;
    private readonly PurchaseRepository _purchaseRepo;
    private readonly AuditLogRepository _auditRepo;
    private readonly SettingsRepository _settingsRepo;
    private readonly SqliteBackupService _backupService;
    private readonly FormatABlockCodec _formatACodec;
    private readonly PurchaseImportService _purchaseImportService;
    private readonly MaterialImportService _materialImportService;
    private readonly AccountingService _accountingService;

    public Phase3AccountingIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "FinTallyPhase3Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        var options = new DatabaseOptions
        {
            DatabasePath = Path.Combine(_tempDir, "fintally_p3.db"),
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
        _settingsRepo = new SettingsRepository(_connectionFactory);
        _backupService = new SqliteBackupService(_connectionFactory, options);
        _formatACodec = new FormatABlockCodec();

        _purchaseImportService = new PurchaseImportService(
            new ThirdPartyVoucherBlockParser(), _supplierRepo, _batchRepo, _purchaseRepo, _backupService, _settingsRepo, _auditRepo, _connectionFactory);
        _materialImportService = new MaterialImportService(
            new MaterialMasterParser(), _supplierRepo, _materialRepo, _batchRepo, _backupService, _settingsRepo, _auditRepo, _connectionFactory);
        _accountingService = new AccountingService(
            _purchaseRepo, _materialRepo, _formatACodec, new AccountingFlatExcelExporter(), new AuxiliaryExcelService(), _auditRepo);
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
    public async Task EndToEnd_Accounting_RefDocMonthSplitPrices_Exceptions_WeightRepair_AndExports()
    {
        await _initializer.InitializeAsync();

        // 1. 先导入采购开单（供应商为工商全称：示例乙机械有限公司，单据日期 2026-12-18）
        string purchasePath = Path.Combine(_tempDir, "purchase_p3.xlsx");
        CreatePurchaseWorkbookForAccounting(purchasePath);

        PurchaseImportPreview pPreview = await _purchaseImportService.PreviewImportAsync(purchasePath);
        Assert.Equal(6, pPreview.NewCount);
        await _purchaseImportService.CommitImportAsync(pPreview);

        // 2. 再导入物料价格表（供应商写简称「示例乙机械」，上半年/下半年分两段调价 + 1 条按件固定 + 1 条待批价格）
        string materialPath = Path.Combine(_tempDir, "material_p3.xlsx");
        CreateMaterialWorkbookForAccounting(materialPath);

        MaterialImportPreview mPreview = await _materialImportService.PreviewImportAsync(materialPath);
        UnresolvedSupplierItem unresolved = Assert.Single(mPreview.UnresolvedSuppliers);
        Assert.NotNull(unresolved.SuggestedSupplierId);

        var resolutions = new Dictionary<string, SupplierResolutionChoice>(StringComparer.OrdinalIgnoreCase)
        {
            ["示例乙机械"] = new SupplierResolutionChoice("示例乙机械", unresolved.SuggestedSupplierId, null)
        };
        await _materialImportService.CommitImportAsync(mPreview, resolutions);

        // 3. 执行批量财务核算
        AccountingRunSummary run = await _accountingService.RunCalculationAsync(new AccountingRunFilter());
        Assert.Equal(6, run.TotalEvaluated);
        Assert.Equal(3, run.CalculatedCount);       // H1超重封顶 + H2偏轻 + 按件固定
        Assert.Equal(1, run.OverweightCappedCount); // H1 超重封顶
        Assert.Equal(1, run.MissingWeightCount);    // 缺送货重量
        Assert.Equal(1, run.MissingPriceCount);     // 待批价格为空
        Assert.Equal(1, run.MissingMaterialCount);  // 未建档物料

        IReadOnlyList<PurchaseDetailView> details = await _accountingService.QueryDetailsAsync(new PurchaseQueryFilter(Limit: 50));

        // 校验引用单号 PV-2026-04 命中上半年 10.55 元、超重封顶偏差归 0、2 位精度舍入
        PurchaseDetailView h1Item = Assert.Single(details, d => d.RefDocNo == "PV-2026-04-00161");
        Assert.Equal(CalcStatus.Calculated, h1Item.CalcStatus);
        Assert.True(h1Item.IsOverweightCapped);
        Assert.Equal(0m, h1Item.UnitWeightDeviation);
        Assert.Equal(976.06m, h1Item.GrossAmount);
        Assert.Equal(863.77m, h1Item.NetAmount);
        Assert.Equal(112.29m, h1Item.TaxAmount);

        // 校验引用单号 PV-2026-08 命中下半年 11.125 -> 11.13 元、偏轻 2.345 -> 2.35（负偏差 -0.15）
        PurchaseDetailView h2Item = Assert.Single(details, d => d.RefDocNo == "PV-2026-08-00626");
        Assert.Equal(CalcStatus.Calculated, h2Item.CalcStatus);
        Assert.False(h2Item.IsOverweightCapped);
        Assert.Equal(-0.15m, h2Item.UnitWeightDeviation);
        Assert.Equal(2616.00m, h2Item.GrossAmount);
        Assert.Equal(2315.04m, h2Item.NetAmount);
        Assert.Equal(300.96m, h2Item.TaxAmount);

        // 校验按件固定单价模式（12.3456 -> 12.35 * 50 = 617.50）
        PurchaseDetailView fixedItem = Assert.Single(details, d => d.Spec == "FIX-001");
        Assert.Equal(CalcStatus.Calculated, fixedItem.CalcStatus);
        Assert.Null(fixedItem.UnitWeightDeviation);
        Assert.Equal(617.50m, fixedItem.GrossAmount);

        // 4. 补录缺重行的送货重量（1.440kg == 图重 1.440kg）并触发自动重算
        PurchaseDetailView missingW = Assert.Single(details, d => d.CalcStatus == CalcStatus.MissingWeight);
        bool repaired = await _accountingService.UpdateDeliveryWeightAndRecalculateAsync(missingW.PurchaseItemId, 1.440m);
        Assert.True(repaired);

        IReadOnlyList<PurchaseDetailView> afterRepair = await _accountingService.QueryDetailsAsync(new PurchaseQueryFilter(Limit: 50));
        PurchaseDetailView fixedWeightRow = Assert.Single(afterRepair, d => d.PurchaseItemId == missingW.PurchaseItemId);
        Assert.Equal(CalcStatus.Calculated, fixedWeightRow.CalcStatus);
        Assert.Equal(0m, fixedWeightRow.UnitWeightDeviation);
        Assert.Equal(144.00m, fixedWeightRow.GrossAmount);

        // 5. 维护发票号并验证双模式导出（格式 A + 核算平铺汇总表）
        await _accountingService.UpdateVoucherInvoiceNoAsync(h1Item.VoucherId, "16269241");

        string formatAPath = Path.Combine(_tempDir, "accounting_format_a.xlsx");
        string flatPath = Path.Combine(_tempDir, "accounting_flat.xlsx");

        (int vCount, int iCount) = await _accountingService.ExportCalculatedFormatAAsync(formatAPath, new PurchaseQueryFilter(CalcStatus: CalcStatus.Calculated));
        Assert.Equal(1, vCount);
        Assert.Equal(4, iCount);

        ParsedFormatAWorkbook roundTrip = await _formatACodec.ParseAsync(formatAPath);
        Assert.Empty(roundTrip.Warnings);
        Assert.Equal("16269241", roundTrip.Vouchers[0].InvoiceNo);
        Assert.Equal(976.06m + 2616.00m + 617.50m + 144.00m, roundTrip.Vouchers[0].DeclaredGrossTotal);

        int flatCount = await _accountingService.ExportAccountingFlatSummaryAsync(flatPath, new PurchaseQueryFilter(CalcStatus: CalcStatus.Calculated));
        Assert.Equal(4, flatCount);
        Assert.True(File.Exists(flatPath));

        using (var flatWb = new XLWorkbook(flatPath))
        {
            IXLWorksheet flatWs = flatWb.Worksheet("财务核算明细");
            Assert.Equal("已核算", flatWs.Cell(2, 22).GetString());
        }
    }

    private static void CreatePurchaseWorkbookForAccounting(string path)
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("Sheet1");

        ws.Cell(1, 6).Value = "采购开单";
        ws.Cell(2, 8).Value = "日期"; ws.Cell(2, 9).Value = "2026-12-18";
        ws.Cell(2, 10).Value = "单号"; ws.Cell(2, 11).Value = "PK-2026-12-00100";
        ws.Cell(4, 1).Value = "单据类型"; ws.Cell(4, 2).Value = "估价冲回";
        ws.Cell(4, 3).Value = "供应商"; ws.Cell(4, 4).Value = "示例乙机械有限公司";

        string[] headers = ["仓库名称", "货品名称", "规格", "单位", "数量", "引用单号", "送货重量"];
        for (int c = 0; c < headers.Length; c++) ws.Cell(6, c + 1).Value = headers[c];

        // 行 7：上半年 2026-04，超重封顶
        ws.Cell(7, 1).Value = "公司仓库"; ws.Cell(7, 2).Value = "抱箍焊合"; ws.Cell(7, 3).Value = "SPEC-A"; ws.Cell(7, 4).Value = "件"; ws.Cell(7, 5).Value = 37m; ws.Cell(7, 6).Value = "PV-2026-04-00161"; ws.Cell(7, 7).Value = 2.620m;
        // 行 8：下半年 2026-08，同规格调价后，送货偏轻
        ws.Cell(8, 1).Value = "公司仓库"; ws.Cell(8, 2).Value = "抱箍焊合"; ws.Cell(8, 3).Value = "SPEC-A"; ws.Cell(8, 4).Value = "件"; ws.Cell(8, 5).Value = 100m; ws.Cell(8, 6).Value = "PV-2026-08-00626"; ws.Cell(8, 7).Value = 2.345m;
        // 行 9：按件固定单价（无送货重量）
        ws.Cell(9, 1).Value = "公司仓库"; ws.Cell(9, 2).Value = "标准密封件"; ws.Cell(9, 3).Value = "FIX-001"; ws.Cell(9, 4).Value = "件"; ws.Cell(9, 5).Value = 50m; ws.Cell(9, 6).Value = "PV-2026-05-00010";
        // 行 10：公斤封顶但缺少送货重量 -> MissingWeight
        ws.Cell(10, 1).Value = "公司仓库"; ws.Cell(10, 2).Value = "等重焊合件"; ws.Cell(10, 3).Value = "SPEC-EQ"; ws.Cell(10, 4).Value = "件"; ws.Cell(10, 5).Value = 10m; ws.Cell(10, 6).Value = "PV-2026-03-00001";
        // 行 11：物料存在但批准单价为空 -> MissingPrice
        ws.Cell(11, 1).Value = "公司仓库"; ws.Cell(11, 2).Value = "待批价件"; ws.Cell(11, 3).Value = "SPEC-NOPRICE"; ws.Cell(11, 4).Value = "件"; ws.Cell(11, 5).Value = 20m; ws.Cell(11, 6).Value = "PV-2026-03-00002"; ws.Cell(11, 7).Value = 1.0m;
        // 行 12：未建档物料 -> MissingMaterial
        ws.Cell(12, 1).Value = "公司仓库"; ws.Cell(12, 2).Value = "未知物料"; ws.Cell(12, 3).Value = "UNKNOWN-999"; ws.Cell(12, 4).Value = "件"; ws.Cell(12, 5).Value = 5m; ws.Cell(12, 6).Value = "PV-2026-03-00003"; ws.Cell(12, 7).Value = 1.0m;

        ws.Cell(13, 1).Value = "合计"; ws.Cell(13, 5).Value = 222m;
        wb.SaveAs(path);
    }

    private static void CreateMaterialWorkbookForAccounting(string path)
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("Sheet1");

        string[] headers = ["供应商", "货品名称", "规格型号", "图纸重量/kg", "批准价格元/kg", "起始日期", "终止日期", "税率", "计价方式"];
        for (int c = 0; c < headers.Length; c++) ws.Cell(1, c + 1).Value = headers[c];

        // SPEC-A 上半年价格 10.55
        ws.Cell(2, 1).Value = "示例乙机械"; ws.Cell(2, 2).Value = "抱箍焊合"; ws.Cell(2, 3).Value = "SPEC-A"; ws.Cell(2, 4).Value = 2.500m; ws.Cell(2, 5).Value = 10.55m; ws.Cell(2, 6).Value = "2026/01/01"; ws.Cell(2, 7).Value = "2026/06/30"; ws.Cell(2, 8).Value = "13%"; ws.Cell(2, 9).Value = "公斤封顶";
        // SPEC-A 下半年价格 11.125
        ws.Cell(3, 1).Value = "示例乙机械"; ws.Cell(3, 2).Value = "抱箍焊合"; ws.Cell(3, 3).Value = "SPEC-A"; ws.Cell(3, 4).Value = 2.500m; ws.Cell(3, 5).Value = 11.125m; ws.Cell(3, 6).Value = "2026/07/01"; ws.Cell(3, 7).Value = "2026/12/31"; ws.Cell(3, 8).Value = "13%"; ws.Cell(3, 9).Value = "公斤封顶";
        // FIX-001 按件固定单价 12.3456
        ws.Cell(4, 1).Value = "示例乙机械"; ws.Cell(4, 2).Value = "标准密封件"; ws.Cell(4, 3).Value = "FIX-001"; ws.Cell(4, 4).Value = 0m; ws.Cell(4, 5).Value = 12.3456m; ws.Cell(4, 6).Value = "2026/01/01"; ws.Cell(4, 7).Value = "2026/12/31"; ws.Cell(4, 8).Value = "13%"; ws.Cell(4, 9).Value = "按件固定";
        // SPEC-EQ 公斤封顶 1.440kg @ 10.00
        ws.Cell(5, 1).Value = "示例乙机械"; ws.Cell(5, 2).Value = "等重焊合件"; ws.Cell(5, 3).Value = "SPEC-EQ"; ws.Cell(5, 4).Value = 1.440m; ws.Cell(5, 5).Value = 10.00m; ws.Cell(5, 6).Value = "2026/01/01"; ws.Cell(5, 7).Value = "2026/12/31"; ws.Cell(5, 8).Value = "13%"; ws.Cell(5, 9).Value = "公斤封顶";
        // SPEC-NOPRICE 待批价格为空
        ws.Cell(6, 1).Value = "示例乙机械"; ws.Cell(6, 2).Value = "待批价件"; ws.Cell(6, 3).Value = "SPEC-NOPRICE"; ws.Cell(6, 4).Value = 1.000m; ws.Cell(6, 5).Value = ""; ws.Cell(6, 6).Value = "2026/01/01"; ws.Cell(6, 7).Value = "2026/12/31"; ws.Cell(6, 8).Value = "13%"; ws.Cell(6, 9).Value = "公斤封顶";

        wb.SaveAs(path);
    }
}
