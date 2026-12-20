using ClosedXML.Excel;
using FinTally.Application.Models;
using FinTally.Application.Services;
using FinTally.Domain.Engines;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Infrastructure.Excel;
using FinTally.Infrastructure.Persistence;
using FinTally.Infrastructure.Persistence.Repositories;
using Microsoft.Data.Sqlite;

namespace FinTally.Integration.Tests;

public sealed class Phase2ExcelAndWorkflowIntegrationTests : IDisposable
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
    private readonly ThirdPartyVoucherBlockParser _purchaseParser;
    private readonly MaterialMasterParser _materialParser;
    private readonly FormatABlockCodec _formatACodec;
    private readonly ExcelTemplateGenerator _templateGenerator;
    private readonly PurchaseImportService _purchaseImportService;
    private readonly MaterialImportService _materialImportService;
    private readonly PurchaseQueryExportService _purchaseQueryExportService;

    public Phase2ExcelAndWorkflowIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "FinTallyPhase2Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        var options = new DatabaseOptions
        {
            DatabasePath = Path.Combine(_tempDir, "fintally_p2.db"),
            BackupDirectory = Path.Combine(_tempDir, "backups"),
            MaxBackupRetentionCount = 10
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

        _purchaseParser = new ThirdPartyVoucherBlockParser();
        _materialParser = new MaterialMasterParser();
        _formatACodec = new FormatABlockCodec();
        _templateGenerator = new ExcelTemplateGenerator();

        _purchaseImportService = new PurchaseImportService(
            _purchaseParser, _supplierRepo, _batchRepo, _purchaseRepo, _backupService, _settingsRepo, _auditRepo, _connectionFactory);
        _materialImportService = new MaterialImportService(
            _materialParser, _supplierRepo, _materialRepo, _batchRepo, _backupService, _settingsRepo, _auditRepo, _connectionFactory);
        _purchaseQueryExportService = new PurchaseQueryExportService(
            _purchaseRepo, _formatACodec, _templateGenerator, _auditRepo);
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
    public async Task PurchaseImport_MultiVoucherSheet_ThreeTierDedup_ConflictOverwrite_AndRevert()
    {
        await _initializer.InitializeAsync();

        string file1 = Path.Combine(_tempDir, "thirdparty_multi_vouchers.xlsx");
        CreateAttachment1MultiVoucherWorkbook(file1);

        // 1. 首次预览并入库（同 Sheet 纵向 2 张 PK 单据，共 6 条明细）
        PurchaseImportPreview preview1 = await _purchaseImportService.PreviewImportAsync(file1);
        Assert.False(preview1.IsExactFileDuplicate);
        Assert.Equal(2, preview1.VoucherCount);
        Assert.Equal(6, preview1.NewCount);
        Assert.Equal(0, preview1.InvalidCount);
        Assert.True(preview1.CanCommit);

        // 验证同单内不同 PV 引用单号的同一图号与空规格行全部正确提取
        Assert.Contains(preview1.Items, i => i.Spec == "GV03203010019" && i.RefYearMonth == "2026-02");
        Assert.Contains(preview1.Items, i => i.Spec == "GV03203010019" && i.RefYearMonth == "2026-05");
        Assert.Contains(preview1.Items, i => i.MaterialName == "硅胶圈(WX)" && i.Spec == string.Empty);
        Assert.Contains(preview1.Items, i => i.DocNo == "PK-2026-12-00033" && i.DeliveryWeight == 2.620m && i.RefYearMonth == "2026-04");

        PurchaseImportCommitResult commit1 = await _purchaseImportService.CommitImportAsync(preview1);
        Assert.Equal(2, commit1.VoucherCount);
        Assert.Equal(6, commit1.InsertedRows);
        Assert.NotNull(commit1.BackupFileName);

        // 2. 第 1 层防重：完全相同文件重复导入被 SHA-256 拦截
        PurchaseImportPreview dupFilePreview = await _purchaseImportService.PreviewImportAsync(file1);
        Assert.True(dupFilePreview.IsExactFileDuplicate);
        Assert.Equal(commit1.BatchNo, dupFilePreview.DuplicateBatchNo);
        Assert.False(dupFilePreview.CanCommit);

        // 3. 第 2 层防重 + 冲突裁决：新文件含 1 条重复、1 条数量修改冲突、1 条新增
        string file2 = Path.Combine(_tempDir, "thirdparty_overlap_and_conflict.xlsx");
        CreateOverlapAndConflictWorkbook(file2);

        PurchaseImportPreview preview2 = await _purchaseImportService.PreviewImportAsync(file2);
        Assert.False(preview2.IsExactFileDuplicate);
        Assert.Equal(1, preview2.DuplicateCount);
        Assert.Equal(1, preview2.ConflictCount);
        Assert.Equal(1, preview2.NewCount);
        Assert.Equal(0, preview2.InvalidCount);

        PurchasePreviewItem conflictRow = Assert.Single(preview2.Items, i => i.Bucket == ImportRowBucket.Conflict);
        var decisions = new Dictionary<string, ConflictDecision>(StringComparer.Ordinal)
        {
            [conflictRow.BusinessKey] = ConflictDecision.OverwriteAndRecalculate
        };

        PurchaseImportCommitResult commit2 = await _purchaseImportService.CommitImportAsync(preview2, decisions);
        Assert.Equal(1, commit2.InsertedRows);
        Assert.Equal(1, commit2.UpdatedRows);
        Assert.Equal(1, commit2.SkippedRows);

        // 验证数据库现状：共 7 条明细，且冲突行数量已被覆盖为 120
        IReadOnlyList<PurchaseDetailView> allDetails = await _purchaseQueryExportService.QueryDetailsAsync(new PurchaseQueryFilter(Limit: 100));
        Assert.Equal(7, allDetails.Count);
        PurchaseDetailView overwritten = Assert.Single(allDetails, d => d.DocNo == "PK-2026-12-00033" && d.RefDocNo == "PV-2026-04-00161");
        Assert.Equal(120m, overwritten.Quantity);

        // 4. 批次一键撤销校验 (P0-2)：撤销批次 2 仅删除批次 2 新增的 1 行，并将冲突覆盖行还原回批次 1 原值 100！
        int reverted = await _purchaseImportService.RevertBatchAsync(commit2.BatchId, commit2.BatchNo);
        Assert.Equal(1, reverted);

        IReadOnlyList<PurchaseDetailView> afterRevert = await _purchaseQueryExportService.QueryDetailsAsync(new PurchaseQueryFilter(Limit: 100));
        Assert.Equal(6, afterRevert.Count);
        PurchaseDetailView restoredRow = Assert.Single(afterRevert, d => d.DocNo == "PK-2026-12-00033" && d.RefDocNo == "PV-2026-04-00161");
        Assert.Equal(100m, restoredRow.Quantity);
    }

    [Fact]
    public async Task MaterialImport_Attachment2DirtyData_AliasAutoSuggest_AndOverlapBlock()
    {
        await _initializer.InitializeAsync();

        // 预先在库中写入工商全称（模拟采购单已先导入的场景）
        Supplier canonical = await _supplierRepo.GetOrCreateByCanonicalNameAsync("诸城市盛祥机械有限公司");

        string matFile = Path.Combine(_tempDir, "material_attachment2.xlsx");
        CreateAttachment2MaterialWorkbook(matFile);

        // 1. 预检：识别简称“盛祥机械”并自动推荐绑定到“诸城市盛祥机械有限公司”
        MaterialImportPreview preview = await _materialImportService.PreviewImportAsync(matFile);
        Assert.True(preview.CanCommit);
        Assert.Equal(5, preview.TotalCount);
        Assert.Equal(1, preview.VoidedCount);       // RMV1306030006作废
        Assert.Equal(1, preview.PendingPriceCount); // 空批准价格行
        Assert.Equal(0, preview.InvalidCount);
        Assert.False(preview.RangeCheckReport.HasConflicts);

        UnresolvedSupplierItem unresolved = Assert.Single(preview.UnresolvedSuppliers);
        Assert.Equal("盛祥机械", unresolved.RawAliasName);
        Assert.Equal(canonical.Id, unresolved.SuggestedSupplierId);

        // 验证含“/一次性结算”产生人工提醒，双同名备注列各自正确分离
        ParsedMaterialPriceRow specialRow = Assert.Single(preview.Rows, r => r.RawSpecText == "GMV1401220061/一次性结算");
        Assert.NotNull(specialRow.AdvisoryWarning);
        Assert.Equal("价格备注J", specialRow.PriceRemark);
        Assert.Equal("确认备注M", specialRow.ConfirmRemark);

        // 2. 提交并绑定简称映射
        var resolutions = new Dictionary<string, SupplierResolutionChoice>(StringComparer.OrdinalIgnoreCase)
        {
            ["盛祥机械"] = new SupplierResolutionChoice("盛祥机械", canonical.Id, null)
        };
        MaterialImportCommitResult commit = await _materialImportService.CommitImportAsync(preview, resolutions);
        Assert.Equal(5, commit.InsertedRules);
        Assert.Equal(1, commit.VoidedRecorded);

        // 验证简称“盛祥机械”已持久化绑定至全称，且不同版本 GMV1401220051 / GMV1401220051a 均独立入库
        Supplier? viaAlias = await _supplierRepo.FindByNameOrAliasAsync("盛祥机械");
        Assert.NotNull(viaAlias);
        Assert.Equal(canonical.Id, viaAlias!.Id);

        IReadOnlyList<MaterialPriceRuleView> activeRules = await _materialImportService.QueryRulesAsync(canonical.Id, includeVoided: false);
        Assert.Equal(4, activeRules.Count);
        Assert.Contains(activeRules, r => r.RawSpecText == "GMV1401220051" && r.DrawingWeight == 14.71m);
        Assert.Contains(activeRules, r => r.RawSpecText == "GMV1401220051a" && r.DrawingWeight == 14.74m);

        // 3. 验证与库中已有区间重叠的物料表会被扫描线强拦截
        string overlapFile = Path.Combine(_tempDir, "material_overlap.xlsx");
        CreateOverlappingMaterialWorkbook(overlapFile);

        MaterialImportPreview overlapPreview = await _materialImportService.PreviewImportAsync(overlapFile);
        Assert.True(overlapPreview.RangeCheckReport.HasConflicts);
        Assert.False(overlapPreview.CanCommit);
    }

    [Fact]
    public async Task FormatA_MultiVoucherVerticalExport_AndRoundTripParse_WithExact4Decimals()
    {
        await _initializer.InitializeAsync();

        // 准备 2 张已核算单据验证格式 A 纵向导出与回读零误差
        PricingCalculationResult calc1 = PricingCalculator.Calculate(
            new PricingCalculationInput(PricingMode.WeightCappedKg, 37m, 2.620m, 2.500m, 10.55m, 0.13m));
        PricingCalculationResult calc2 = PricingCalculator.Calculate(
            new PricingCalculationInput(PricingMode.WeightCappedKg, 100m, 2.345m, 2.500m, 11.125m, 0.13m));

        var blocks = new List<FormatAVoucherBlock>
        {
            new(
                DocNo: "PK-2026-12-00008",
                DocDate: new DateOnly(2026, 12, 3),
                DocType: "估价冲回",
                SupplierName: "诸城市吉昶机械有限公司",
                InvoiceNo: "16269241",
                DeclaredGrossTotal: calc1.GrossAmount,
                Items:
                [
                    new FormatAItemRow(1, "公司仓库", "抱箍焊合", "RGV3306010006", "件", 37m,
                        calc1.ComputedUnitPrice, calc1.NetAmount, calc1.TaxAmount, calc1.GrossAmount,
                        "PV-2026-04-00161", 2.620m, 2.500m, 10.55m, calc1.UnitWeightDeviation)
                ]),
            new(
                DocNo: "PK-2026-12-00009",
                DocDate: new DateOnly(2026, 12, 5),
                DocType: "估价冲回",
                SupplierName: "诸城市盛祥机械有限公司",
                InvoiceNo: "16269999",
                DeclaredGrossTotal: calc2.GrossAmount,
                Items:
                [
                    new FormatAItemRow(1, "公司仓库", "电机支座焊合", "RMV1306030006", "件", 100m,
                        calc2.ComputedUnitPrice, calc2.NetAmount, calc2.TaxAmount, calc2.GrossAmount,
                        "PV-2026-08-00626", 2.345m, 2.500m, 11.125m, calc2.UnitWeightDeviation)
                ])
        };

        string outPath = Path.Combine(_tempDir, "format_a_multi.xlsx");
        await _formatACodec.ExportAsync(outPath, blocks);

        // 回读验证 2 张纵向拼接单据与所有 4 位金额、负零偏差完全一致
        ParsedFormatAWorkbook parsed = await _formatACodec.ParseAsync(outPath);
        Assert.Empty(parsed.Warnings);
        Assert.Equal(2, parsed.Vouchers.Count);

        FormatAVoucherBlock v1 = parsed.Vouchers[0];
        Assert.Equal("PK-2026-12-00008", v1.DocNo);
        Assert.Equal("16269241", v1.InvoiceNo);
        Assert.Equal(975.8750m, v1.DeclaredGrossTotal);
        FormatAItemRow i1 = Assert.Single(v1.Items);
        Assert.Equal(0m, i1.UnitWeightDeviation); // 超重归零
        Assert.Equal(863.6062m, i1.NetAmount);
        Assert.Equal(112.2688m, i1.TaxAmount);
        Assert.Equal(975.8750m, i1.GrossAmount);

        FormatAVoucherBlock v2 = parsed.Vouchers[1];
        Assert.Equal("PK-2026-12-00009", v2.DocNo);
        Assert.Equal(2608.8125m, v2.DeclaredGrossTotal);
        FormatAItemRow i2 = Assert.Single(v2.Items);
        Assert.Equal(-0.155m, i2.UnitWeightDeviation); // 偏轻为负值
        Assert.Equal(2308.6836m, i2.NetAmount);
        Assert.Equal(300.1289m, i2.TaxAmount);
        Assert.Equal(2608.8125m, i2.GrossAmount);

        // 顺带验证空白模板生成器生成的两类模板都能被各自解析器干净读取
        string matTpl = Path.Combine(_tempDir, "tpl_material.xlsx");
        string purTpl = Path.Combine(_tempDir, "tpl_purchase.xlsx");
        await _templateGenerator.GenerateMaterialTemplateAsync(matTpl);
        await _templateGenerator.GeneratePurchaseSampleTemplateAsync(purTpl);

        ParsedMaterialWorkbook matTplParsed = await _materialParser.ParseAsync(matTpl);
        Assert.Equal(2, matTplParsed.Rows.Count);
        Assert.All(matTplParsed.Rows, r => Assert.Null(r.ValidationError));

        ParsedPurchaseWorkbook purTplParsed = await _purchaseParser.ParseAsync(purTpl);
        Assert.Single(purTplParsed.Vouchers);
        Assert.Equal(2, purTplParsed.Vouchers[0].Items.Count);
    }

    private static void CreateAttachment1MultiVoucherWorkbook(string path)
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("Sheet1");

        // 单据 1（高度还原附件 1：无送货重量列、混用全半角括号、同图号不同 PV、空规格）
        ws.Cell(1, 6).Value = "采购开单";
        ws.Cell(2, 2).Value = "审核";
        ws.Cell(2, 8).Value = "日期";
        ws.Cell(2, 9).Value = "2026-12-18";
        ws.Cell(2, 10).Value = "单号";
        ws.Cell(2, 11).Value = "PK-2026-12-00032";
        ws.Cell(4, 1).Value = "单据类型";
        ws.Cell(4, 2).Value = "估价冲回";
        ws.Cell(4, 3).Value = "供应商";
        ws.Cell(4, 4).Value = "日照兴伟橡塑有限公司";
        ws.Cell(5, 1).Value = "结算单位";
        ws.Cell(5, 2).Value = "日照兴伟橡塑有限公司";

        string[] h1 = ["仓库名称", "货品名称", "规格", "单位", "数量", "单价", "税率", "税款", "货款", "引用单号", "备注", "附项"];
        for (int c = 0; c < h1.Length; c++) ws.Cell(6, c + 1).Value = h1[c];

        ws.Cell(7, 1).Value = "公司仓库"; ws.Cell(7, 2).Value = "胶板（WX)"; ws.Cell(7, 3).Value = "GV03203010019"; ws.Cell(7, 4).Value = "件"; ws.Cell(7, 5).Value = 271m; ws.Cell(7, 10).Value = "PV-2026-02-00500"; ws.Cell(7, 12).Value = ">>";
        ws.Cell(8, 1).Value = "公司仓库"; ws.Cell(8, 2).Value = "胶板（WX)"; ws.Cell(8, 3).Value = "GV03203010019"; ws.Cell(8, 4).Value = "件"; ws.Cell(8, 5).Value = 100m; ws.Cell(8, 10).Value = "PV-2026-05-00442"; ws.Cell(8, 12).Value = ">>";
        ws.Cell(9, 1).Value = "公司仓库"; ws.Cell(9, 2).Value = "硅胶圈（WX）"; ws.Cell(9, 3).Value = ""; ws.Cell(9, 4).Value = "件"; ws.Cell(9, 5).Value = 20m; ws.Cell(9, 10).Value = "PV-2026-02-00499"; ws.Cell(9, 12).Value = ">>";
        ws.Cell(10, 1).Value = "公司仓库"; ws.Cell(10, 2).Value = "硅胶条"; ws.Cell(10, 3).Value = "宽11"; ws.Cell(10, 4).Value = "米"; ws.Cell(10, 5).Value = 30.8m; ws.Cell(10, 10).Value = "PV-2026-08-00625"; ws.Cell(10, 12).Value = ">>";
        ws.Cell(11, 1).Value = "合计"; ws.Cell(11, 5).Value = 421.8m;
        ws.Cell(13, 1).Value = "制单人"; ws.Cell(13, 2).Value = "曾莉雯";
        ws.Cell(14, 1).Value = "审核人"; ws.Cell(14, 2).Value = "徐杨";

        // 单据 2（同 Sheet 纵向拼接，包含「送货重量」列）
        ws.Cell(17, 6).Value = "采购开单";
        ws.Cell(18, 8).Value = "日期"; ws.Cell(18, 9).Value = "2026-12-19";
        ws.Cell(18, 10).Value = "单号"; ws.Cell(18, 11).Value = "PK-2026-12-00033";
        ws.Cell(19, 1).Value = "单据类型"; ws.Cell(19, 2).Value = "估价冲回";
        ws.Cell(19, 3).Value = "供应商"; ws.Cell(19, 4).Value = "诸城市盛祥机械有限公司";

        string[] h2 = ["仓库名称", "货品名称", "规格", "单位", "数量", "引用单号", "送货重量", "备注"];
        for (int c = 0; c < h2.Length; c++) ws.Cell(20, c + 1).Value = h2[c];

        ws.Cell(21, 1).Value = "公司仓库"; ws.Cell(21, 2).Value = "抱箍焊合"; ws.Cell(21, 3).Value = "RGV3306010006"; ws.Cell(21, 4).Value = "件"; ws.Cell(21, 5).Value = 100m; ws.Cell(21, 6).Value = "PV-2026-04-00161"; ws.Cell(21, 7).Value = 2.620m;
        ws.Cell(22, 1).Value = "公司仓库"; ws.Cell(22, 2).Value = "电机支座焊合"; ws.Cell(22, 3).Value = "RMV1306030006"; ws.Cell(22, 4).Value = "件"; ws.Cell(22, 5).Value = 50m; ws.Cell(22, 6).Value = "PV-2026-08-00626"; ws.Cell(22, 7).Value = 2.345m;
        ws.Cell(23, 1).Value = "合计"; ws.Cell(23, 5).Value = 150m;

        wb.SaveAs(path);
    }

    private static void CreateOverlapAndConflictWorkbook(string path)
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("Sheet1");

        ws.Cell(1, 6).Value = "采购开单";
        ws.Cell(2, 8).Value = "日期"; ws.Cell(2, 9).Value = "2026-12-19";
        ws.Cell(2, 10).Value = "单号"; ws.Cell(2, 11).Value = "PK-2026-12-00033";
        ws.Cell(3, 1).Value = "单据类型"; ws.Cell(3, 2).Value = "估价冲回";
        ws.Cell(3, 3).Value = "供应商"; ws.Cell(3, 4).Value = "诸城市盛祥机械有限公司";

        string[] h = ["仓库名称", "货品名称", "规格", "单位", "数量", "引用单号", "送货重量"];
        for (int c = 0; c < h.Length; c++) ws.Cell(4, c + 1).Value = h[c];

        // 行 5：主键相同但数量从 100 改为 120 -> Conflict
        ws.Cell(5, 1).Value = "公司仓库"; ws.Cell(5, 2).Value = "抱箍焊合"; ws.Cell(5, 3).Value = "RGV3306010006"; ws.Cell(5, 4).Value = "件"; ws.Cell(5, 5).Value = 120m; ws.Cell(5, 6).Value = "PV-2026-04-00161"; ws.Cell(5, 7).Value = 2.620m;
        // 行 6：完全一致 -> Duplicate
        ws.Cell(6, 1).Value = "公司仓库"; ws.Cell(6, 2).Value = "电机支座焊合"; ws.Cell(6, 3).Value = "RMV1306030006"; ws.Cell(6, 4).Value = "件"; ws.Cell(6, 5).Value = 50m; ws.Cell(6, 6).Value = "PV-2026-08-00626"; ws.Cell(6, 7).Value = 2.345m;
        // 行 7：全新明细 -> New
        ws.Cell(7, 1).Value = "公司仓库"; ws.Cell(7, 2).Value = "加强筋"; ws.Cell(7, 3).Value = "RGV4403830593"; ws.Cell(7, 4).Value = "件"; ws.Cell(7, 5).Value = 80m; ws.Cell(7, 6).Value = "PV-2026-09-00999"; ws.Cell(7, 7).Value = 0.310m;
        ws.Cell(8, 1).Value = "合计"; ws.Cell(8, 5).Value = 250m;

        wb.SaveAs(path);
    }

    private static void CreateAttachment2MaterialWorkbook(string path)
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("Sheet1");

        string[] headers =
        [
            "序号", "下发日期", "供应商", "货品名称", "规格型号",
            "图纸重量/kg", "批准价格元/kg", "起始日期", "终止日期", "备注",
            "供应商  是否同意", "同意时间", "备注", "税率"
        ];
        for (int c = 0; c < headers.Length; c++) ws.Cell(1, c + 1).Value = headers[c];

        // 行 2：作废行（同序号 176）
        ws.Cell(2, 1).Value = "176"; ws.Cell(2, 2).Value = "6/30/2026"; ws.Cell(2, 3).Value = "盛祥机械"; ws.Cell(2, 4).Value = "电机支座焊合"; ws.Cell(2, 5).Value = "RMV1306030006作废"; ws.Cell(2, 6).Value = 4.22m; ws.Cell(2, 7).Value = 10.5m; ws.Cell(2, 8).Value = "2026/01/01"; ws.Cell(2, 9).Value = "2026/12/31"; ws.Cell(2, 14).Value = "13%";
        // 行 3：有效行（同序号 176）
        ws.Cell(3, 1).Value = "176"; ws.Cell(3, 2).Value = "6/30/2026"; ws.Cell(3, 3).Value = "盛祥机械"; ws.Cell(3, 4).Value = "电机支座焊合"; ws.Cell(3, 5).Value = "RMV1306030006"; ws.Cell(3, 6).Value = 4.22m; ws.Cell(3, 7).Value = 10.5m; ws.Cell(3, 8).Value = "2026/01/01"; ws.Cell(3, 9).Value = "2026/12/31"; ws.Cell(3, 14).Value = "13%";
        // 行 4：版本 1
        ws.Cell(4, 1).Value = "307"; ws.Cell(4, 2).Value = "10/9/2026"; ws.Cell(4, 3).Value = "盛祥机械"; ws.Cell(4, 4).Value = "籽粒升运头焊合"; ws.Cell(4, 5).Value = "GMV1401220051"; ws.Cell(4, 6).Value = 14.71m; ws.Cell(4, 7).Value = 9.8m; ws.Cell(4, 8).Value = "2025/01/01"; ws.Cell(4, 9).Value = "2026/01/31"; ws.Cell(4, 14).Value = "13%";
        // 行 5：修订版 a（待批价格为空）
        ws.Cell(5, 1).Value = "308"; ws.Cell(5, 2).Value = "10/9/2026"; ws.Cell(5, 3).Value = "盛祥机械"; ws.Cell(5, 4).Value = "籽粒升运头焊合"; ws.Cell(5, 5).Value = "GMV1401220051a"; ws.Cell(5, 6).Value = 14.74m; ws.Cell(5, 7).Value = ""; ws.Cell(5, 8).Value = "2025/01/01"; ws.Cell(5, 9).Value = "2026/01/31"; ws.Cell(5, 14).Value = 0.13m;
        // 行 6：带“/一次性结算”与双备注列
        ws.Cell(6, 1).Value = "309"; ws.Cell(6, 2).Value = "10/9/2026"; ws.Cell(6, 3).Value = "盛祥机械"; ws.Cell(6, 4).Value = "筒座"; ws.Cell(6, 5).Value = "GMV1401220061/一次性结算"; ws.Cell(6, 6).Value = 5.39m; ws.Cell(6, 7).Value = 11.2m; ws.Cell(6, 8).Value = "2025/01/01"; ws.Cell(6, 9).Value = "2026/01/31"; ws.Cell(6, 10).Value = "价格备注J"; ws.Cell(6, 11).Value = "同意"; ws.Cell(6, 12).Value = "2026/10/10"; ws.Cell(6, 13).Value = "确认备注M"; ws.Cell(6, 14).Value = "13%";

        wb.SaveAs(path);
    }

    private static void CreateOverlappingMaterialWorkbook(string path)
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("Sheet1");

        string[] headers = ["供应商", "货品名称", "规格型号", "图纸重量/kg", "批准价格元/kg", "起始日期", "终止日期", "税率"];
        for (int c = 0; c < headers.Length; c++) ws.Cell(1, c + 1).Value = headers[c];

        // 与库中 RMV1306030006 (2026/01/01~2026/12/31) 重叠！
        ws.Cell(2, 1).Value = "盛祥机械";
        ws.Cell(2, 2).Value = "电机支座焊合";
        ws.Cell(2, 3).Value = "RMV1306030006";
        ws.Cell(2, 4).Value = 4.22m;
        ws.Cell(2, 5).Value = 11.0m;
        ws.Cell(2, 6).Value = "2026/12/31";
        ws.Cell(2, 7).Value = "2027/06/30";
        ws.Cell(2, 8).Value = "13%";

        wb.SaveAs(path);
    }
}
