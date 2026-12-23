using System.Diagnostics;
using ClosedXML.Excel;
using Dapper;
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

/// <summary>
/// 覆盖全链路架构审计报告（批次 2/3/4）的自动化回归测试套件：
/// P1-1, P1-2, P1-3, P1-5, P1-6, P1-7, P1-8, P1-9, P1-12, P2-5, P2-6, P2-7, P2-9。
/// （注：P0-1~P0-4 已在 MatchingDedupReconcileTests / SqliteDatabaseIntegrationTests / Phase2ExcelAndWorkflowIntegrationTests 中验证。）
/// </summary>
public sealed class AuditRemediationIntegrationTests : IDisposable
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
    private readonly AuxiliaryExcelService _auxExcel;
    private readonly AccountingFlatExcelExporter _flatExporter;
    private readonly SupplierManagementService _supplierService;
    private readonly PurchaseImportService _purchaseImportService;
    private readonly MaterialImportService _materialImportService;
    private readonly AccountingService _accountingService;
    private readonly ReconciliationService _reconciliationService;

    public AuditRemediationIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "FinTallyAuditTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        var options = new DatabaseOptions
        {
            DatabasePath = Path.Combine(_tempDir, "fintally_audit.db"),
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
        _auxExcel = new AuxiliaryExcelService();
        _flatExporter = new AccountingFlatExcelExporter();

        _supplierService = new SupplierManagementService(
            _supplierRepo, _materialRepo, _backupService, _auditRepo, _connectionFactory);
        _purchaseImportService = new PurchaseImportService(
            new ThirdPartyVoucherBlockParser(), _supplierRepo, _batchRepo, _purchaseRepo, _backupService, _settingsRepo, _auditRepo, _connectionFactory);
        _materialImportService = new MaterialImportService(
            new MaterialMasterParser(), _supplierRepo, _materialRepo, _batchRepo, _backupService, _settingsRepo, _auditRepo, _connectionFactory);
        _accountingService = new AccountingService(
            _purchaseRepo, _materialRepo, _formatACodec, _flatExporter, _auxExcel, _auditRepo);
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
    public async Task P1_1_MaterialRuleEdit_Void_Delete_SmartPendingPriceUpsert_AndMaterialBatchRevert()
    {
        await _initializer.InitializeAsync();
        await _supplierService.CreateSupplierAsync("示例乙机械有限公司");

        // 1. 首次导入：1 条待批价格（UnitPrice = null）+ 1 条已定价规则
        string matFile1 = Path.Combine(_tempDir, "mat_pending_v1.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            string[] h = ["供应商", "货品名称", "规格型号", "图纸重量/kg", "批准价格元/kg", "起始日期", "终止日期", "税率"];
            for (int c = 0; c < h.Length; c++) ws.Cell(1, c + 1).Value = h[c];

            ws.Cell(2, 1).Value = "示例乙机械有限公司"; ws.Cell(2, 2).Value = "待批支架"; ws.Cell(2, 3).Value = "PEND-001"; ws.Cell(2, 4).Value = 2.0m; ws.Cell(2, 5).Value = ""; ws.Cell(2, 6).Value = "2026/01/01"; ws.Cell(2, 7).Value = "2026/12/31"; ws.Cell(2, 8).Value = "13%";
            ws.Cell(3, 1).Value = "示例乙机械有限公司"; ws.Cell(3, 2).Value = "可删支架"; ws.Cell(3, 3).Value = "DEL-001"; ws.Cell(3, 4).Value = 1.5m; ws.Cell(3, 5).Value = 10.0m; ws.Cell(3, 6).Value = "2026/01/01"; ws.Cell(3, 7).Value = "2026/06/30"; ws.Cell(3, 8).Value = "13%";
            wb.SaveAs(matFile1);
        }

        MaterialImportPreview p1 = await _materialImportService.PreviewImportAsync(matFile1);
        MaterialImportCommitResult c1 = await _materialImportService.CommitImportAsync(p1);
        Assert.Equal(2, c1.InsertedRules);

        // 2. 二次导入同区间且填写了批准价格 -> 应自动识别为「智能补价更新」，不报区间重叠冲突！
        string matFile2 = Path.Combine(_tempDir, "mat_pending_v2.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            string[] h = ["供应商", "货品名称", "规格型号", "图纸重量/kg", "批准价格元/kg", "起始日期", "终止日期", "税率"];
            for (int c = 0; c < h.Length; c++) ws.Cell(1, c + 1).Value = h[c];

            ws.Cell(2, 1).Value = "示例乙机械有限公司"; ws.Cell(2, 2).Value = "待批支架"; ws.Cell(2, 3).Value = "PEND-001"; ws.Cell(2, 4).Value = 2.0m; ws.Cell(2, 5).Value = 12.50m; ws.Cell(2, 6).Value = "2026/01/01"; ws.Cell(2, 7).Value = "2026/12/31"; ws.Cell(2, 8).Value = "13%";
            ws.Cell(3, 1).Value = "示例乙机械有限公司"; ws.Cell(3, 2).Value = "可删支架"; ws.Cell(3, 3).Value = "DEL-001"; ws.Cell(3, 4).Value = 1.5m; ws.Cell(3, 5).Value = 11.0m; ws.Cell(3, 6).Value = "2026/07/01"; ws.Cell(3, 7).Value = "2026/12/31"; ws.Cell(3, 8).Value = "13%";
            wb.SaveAs(matFile2);
        }

        MaterialImportPreview p2 = await _materialImportService.PreviewImportAsync(matFile2, updateExistingPendingPrices: true);
        Assert.False(p2.RangeCheckReport.HasConflicts);
        Assert.NotNull(p2.PendingPriceUpdatesByRowNo);
        Assert.Single(p2.PendingPriceUpdatesByRowNo!);
        MaterialImportCommitResult c2 = await _materialImportService.CommitImportAsync(p2, updateExistingPendingPrices: true);
        Assert.Equal(1, c2.UpdatedPendingRules);
        Assert.Equal(1, c2.InsertedRules);

        IReadOnlyList<MaterialPriceRuleView> rules = await _materialRepo.QueryPriceRuleViewsAsync();
        MaterialPriceRuleView pendRule = Assert.Single(rules, r => r.SpecCode == "PEND-001");
        Assert.Equal(12.50m, pendRule.UnitPrice);

        // 3. 编辑规则 + 区间重叠拦截
        MaterialPriceRuleView delH1 = Assert.Single(rules, r => r.SpecCode == "DEL-001" && r.EffectiveFrom == new DateOnly(2026, 1, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _materialImportService.UpdatePriceRuleAsync(new MaterialPriceRuleUpdateRequest(
            RuleId: delH1.RuleId,
            PricingMode: PricingMode.WeightCappedKg,
            DrawingWeight: 1.5m,
            UnitPrice: 10.5m,
            TaxRate: 0.13m,
            EffectiveFrom: new DateOnly(2026, 1, 1),
            EffectiveTo: new DateOnly(2026, 8, 1), // 与下半年 7/1~12/31 重叠，必须拦截！
            PriceRemark: "非法扩展")));

        // 合法修改单价与备注
        await _materialImportService.UpdatePriceRuleAsync(new MaterialPriceRuleUpdateRequest(
            RuleId: delH1.RuleId,
            PricingMode: PricingMode.WeightCappedKg,
            DrawingWeight: 1.6m,
            UnitPrice: 10.8m,
            TaxRate: 0.13m,
            EffectiveFrom: new DateOnly(2026, 1, 1),
            EffectiveTo: new DateOnly(2026, 6, 30),
            PriceRemark: "正常调价"));

        // 4. 作废/恢复生效 + 撤销批次 c2 + 删除单条规则
        await _materialImportService.SetRuleVoidedAsync(delH1.RuleId, isVoided: true);
        Assert.True((await _materialRepo.QueryPriceRuleViewsAsync(includeVoided: true)).Single(r => r.RuleId == delH1.RuleId).IsVoided);
        await _materialImportService.SetRuleVoidedAsync(delH1.RuleId, isVoided: false);
        Assert.False((await _materialRepo.QueryPriceRuleViewsAsync(includeVoided: true)).Single(r => r.RuleId == delH1.RuleId).IsVoided);

        int reverted = await _materialImportService.RevertMaterialBatchAsync(c2.BatchId, c2.BatchNo);
        Assert.Equal(1, reverted);

        await _materialImportService.DeleteRuleAsync(delH1.RuleId);
        Assert.DoesNotContain(await _materialRepo.QueryPriceRuleViewsAsync(includeVoided: true), r => r.RuleId == delH1.RuleId);
    }

    [Fact]
    public async Task P1_2_SupplierMerge_MigratesDataAndAliases_AndBlocksWhenPriceIntervalsOverlap()
    {
        await _initializer.InitializeAsync();
        Supplier supFull = await _supplierService.CreateSupplierAsync("示例丙机械有限公司");
        Supplier supShort = await _supplierService.CreateSupplierAsync("示例丙机械");
        Supplier supConflict = await _supplierService.CreateSupplierAsync("示例丙冲突厂");

        // 给 supFull 和 supShort 分别录入不重叠的价格区间
        long matId = (await _materialRepo.GetOrCreateAsync("M-SPEC-1", "测试件", "件")).Id;
        long batchId = await _batchRepo.CreateAsync(new ImportBatch { BatchNo = "MAT-MERGE-1", BatchType = BatchType.Material, SourceFile = "m.xlsx", FileSha256 = "sha1", ImportedAt = SqliteEnumMapper.NowIso() });
        await _materialRepo.InsertPriceRulesBatchAsync(
        [
            new MaterialPriceRule { SupplierId = supFull.Id, MaterialId = matId, RawSpecText = "M-SPEC-1", PricingMode = PricingMode.WeightCappedKg, DrawingWeight = 1m, UnitPrice = 10m, TaxRate = 0.13m, EffectiveFrom = new DateOnly(2026, 1, 1), EffectiveTo = new DateOnly(2026, 6, 30), ImportBatchId = batchId, CreatedAt = SqliteEnumMapper.NowIso() },
            new MaterialPriceRule { SupplierId = supShort.Id, MaterialId = matId, RawSpecText = "M-SPEC-1", PricingMode = PricingMode.WeightCappedKg, DrawingWeight = 1m, UnitPrice = 11m, TaxRate = 0.13m, EffectiveFrom = new DateOnly(2026, 7, 1), EffectiveTo = new DateOnly(2026, 12, 31), ImportBatchId = batchId, CreatedAt = SqliteEnumMapper.NowIso() },
            new MaterialPriceRule { SupplierId = supConflict.Id, MaterialId = matId, RawSpecText = "M-SPEC-1", PricingMode = PricingMode.WeightCappedKg, DrawingWeight = 1m, UnitPrice = 12m, TaxRate = 0.13m, EffectiveFrom = new DateOnly(2026, 3, 1), EffectiveTo = new DateOnly(2026, 8, 31), ImportBatchId = batchId, CreatedAt = SqliteEnumMapper.NowIso() }
        ]);

        // 1. 存在重叠区间时必须拦截合并
        await Assert.ThrowsAsync<InvalidOperationException>(() => _supplierService.MergeSuppliersAsync(supConflict.Id, supFull.Id));

        // 2. 无重叠时合并成功：原简称自动转为目标供应商的别名，全部价格规则迁移到目标供应商，源供应商删除
        await _supplierService.MergeSuppliersAsync(supShort.Id, supFull.Id);

        Supplier? resolvedByShort = await _supplierRepo.FindByNameOrAliasAsync("示例丙机械");
        Assert.NotNull(resolvedByShort);
        Assert.Equal(supFull.Id, resolvedByShort!.Id);

        IReadOnlyList<MaterialPriceRuleView> mergedRules = await _materialRepo.QueryPriceRuleViewsAsync(supFull.Id);
        Assert.Equal(2, mergedRules.Count);
    }

    [Fact]
    public async Task P1_5_And_P1_6_BlankHeaderDoesNotLeakAdjacentLabel_AndInvalidFormatAQtyEmitsWarning()
    {
        // P1-5：单据类型留空紧邻「供应商」标签，绝不能误把「供应商」读成单据类型
        string blankHeaderFile = Path.Combine(_tempDir, "blank_doctype.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            ws.Cell(1, 5).Value = "采购开单";
            ws.Cell(2, 7).Value = "日期"; ws.Cell(2, 8).Value = "2026-12-05";
            ws.Cell(2, 9).Value = "单号"; ws.Cell(2, 10).Value = "PK-2026-12-00501";
            ws.Cell(4, 1).Value = "单据类型"; /* Cell(4,2) 故意为空! */ ws.Cell(4, 3).Value = "供应商"; ws.Cell(4, 4).Value = "诸城市测试机械有限公司";
            string[] headers = ["仓库名称", "货品名称", "规格", "单位", "数量", "引用单号", "送货重量"];
            for (int c = 0; c < headers.Length; c++) ws.Cell(6, c + 1).Value = headers[c];
            ws.Cell(7, 1).Value = "公司仓库"; ws.Cell(7, 2).Value = "件A"; ws.Cell(7, 3).Value = "S1"; ws.Cell(7, 4).Value = "件"; ws.Cell(7, 5).Value = 10m; ws.Cell(7, 6).Value = "PV-2026-12-00001"; ws.Cell(7, 7).Value = 1.0m;
            ws.Cell(8, 1).Value = "合计"; ws.Cell(8, 5).Value = 10m;
            wb.SaveAs(blankHeaderFile);
        }

        ParsedPurchaseWorkbook parsedPurchase = await new ThirdPartyVoucherBlockParser().ParseAsync(blankHeaderFile);
        ParsedPurchaseVoucherBlock v = Assert.Single(parsedPurchase.Vouchers);
        Assert.Null(v.DocType);
        Assert.Equal("诸城市测试机械有限公司", v.SupplierRawName);

        // P1-6：格式 A 中数量列含非法非数字文本时，必须发出显式解析警告而非静默置 0
        string badQtyFormatA = Path.Combine(_tempDir, "bad_qty_format_a.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("采购开单");
            ws.Cell(1, 1).Value = "采购开单";
            ws.Cell(2, 1).Value = "日期"; ws.Cell(2, 2).Value = "2026-12-05";
            ws.Cell(2, 6).Value = "单号"; ws.Cell(2, 7).Value = "PK-2026-12-00502";
            ws.Cell(2, 10).Value = "发票号"; /* Cell(2,11) 留空 */
            ws.Cell(3, 1).Value = "单据类型"; /* Cell(3,2) 留空 */ ws.Cell(3, 6).Value = "供应商"; ws.Cell(3, 7).Value = "诸城市测试机械有限公司";
            string[] cols = ["仓库名称", "货品名称", "规格", "单位", "数量", "含税单价", "金额", "税率", "税额", "价税合计", "引用单号", "送货重量", "图纸重量", "公斤价", "送货重量-图纸重量"];
            for (int c = 0; c < cols.Length; c++) ws.Cell(4, c + 1).Value = cols[c];
            ws.Cell(5, 1).Value = "公司仓库"; ws.Cell(5, 2).Value = "件B"; ws.Cell(5, 3).Value = "S2"; ws.Cell(5, 4).Value = "件"; ws.Cell(5, 5).Value = "数量错误文本"; ws.Cell(5, 8).Value = "13%"; ws.Cell(5, 11).Value = "PV-2026-12-00002";
            wb.SaveAs(badQtyFormatA);
        }

        ParsedFormatAWorkbook parsedFormatA = await _formatACodec.ParseAsync(badQtyFormatA);
        Assert.Contains(parsedFormatA.Warnings, w => w.Contains("数量单元格为空或格式非法"));
        Assert.Null(parsedFormatA.Vouchers[0].DocType);
        Assert.Null(parsedFormatA.Vouchers[0].InvoiceNo);
    }

    [Fact]
    public async Task P1_7_EmptySpecMaterial_SlashChineseSuffixStrip_AndSplitWarehouseDisambiguation()
    {
        await _initializer.InitializeAsync();
        await _supplierService.CreateSupplierAsync("示例乙机械有限公司");

        // 1. 导入含空规格物料（「硅胶圈（WX）」）+ 含「/一次性结算」后缀规格的物料表
        string matPath = Path.Combine(_tempDir, "mat_p1_7.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            string[] h = ["供应商", "货品名称", "规格型号", "图纸重量/kg", "批准价格元/kg", "起始日期", "终止日期", "税率", "计价方式"];
            for (int c = 0; c < h.Length; c++) ws.Cell(1, c + 1).Value = h[c];

            // 空规格物料（按件固定）
            ws.Cell(2, 1).Value = "示例乙机械有限公司"; ws.Cell(2, 2).Value = "硅胶圈（WX）"; ws.Cell(2, 3).Value = ""; ws.Cell(2, 4).Value = 0m; ws.Cell(2, 5).Value = 5.0m; ws.Cell(2, 6).Value = "2026/01/01"; ws.Cell(2, 7).Value = "2026/12/31"; ws.Cell(2, 8).Value = "13%"; ws.Cell(2, 9).Value = "按件固定";
            // 含 /一次性结算 后缀的物料
            ws.Cell(3, 1).Value = "示例乙机械有限公司"; ws.Cell(3, 2).Value = "支架焊合"; ws.Cell(3, 3).Value = "GMV1401220061/一次性结算"; ws.Cell(3, 4).Value = 2.0m; ws.Cell(3, 5).Value = 10.0m; ws.Cell(3, 6).Value = "2026/01/01"; ws.Cell(3, 7).Value = "2026/12/31"; ws.Cell(3, 8).Value = "13%"; ws.Cell(3, 9).Value = "公斤封顶";
            wb.SaveAs(matPath);
        }

        MaterialImportPreview matPreview = await _materialImportService.PreviewImportAsync(matPath, stripSlashChineseSuffix: true);
        Assert.Equal(0, matPreview.InvalidCount);
        Assert.Contains(matPreview.Rows, r => r.NormalizedSpecCode == "NAME:硅胶圈(WX)");
        Assert.Contains(matPreview.Rows, r => r.NormalizedSpecCode == "GMV1401220061" && (r.PriceRemark?.Contains("一次性结算") ?? false));
        await _materialImportService.CommitImportAsync(matPreview, stripSlashChineseSuffix: true);

        // 2. 导入采购开单：含空规格行 + GMV1401220061 + 同单同引同规格分库入库 2 行 + 同单完全重复 2 行
        string purPath = Path.Combine(_tempDir, "pur_p1_7.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            ws.Cell(1, 5).Value = "采购开单";
            ws.Cell(2, 7).Value = "日期"; ws.Cell(2, 8).Value = "2026-12-10";
            ws.Cell(2, 9).Value = "单号"; ws.Cell(2, 10).Value = "PK-2026-12-00701";
            ws.Cell(4, 1).Value = "单据类型"; ws.Cell(4, 2).Value = "采购入库";
            ws.Cell(4, 3).Value = "供应商"; ws.Cell(4, 4).Value = "示例乙机械有限公司";
            string[] headers = ["仓库名称", "货品名称", "规格", "单位", "数量", "引用单号", "送货重量"];
            for (int c = 0; c < headers.Length; c++) ws.Cell(6, c + 1).Value = headers[c];

            // 行 7：空规格「硅胶圈(WX)」
            ws.Cell(7, 1).Value = "A库"; ws.Cell(7, 2).Value = "硅胶圈(WX)"; ws.Cell(7, 3).Value = ""; ws.Cell(7, 4).Value = "个"; ws.Cell(7, 5).Value = 10m; ws.Cell(7, 6).Value = "PV-2026-06-00001";
            // 行 8 & 行 9：同单号+同引用单号+同规格，但分仓库/分数量 -> 应自动追加消歧后缀并作为两条合法 New 明细入库
            ws.Cell(8, 1).Value = "A库"; ws.Cell(8, 2).Value = "支架焊合"; ws.Cell(8, 3).Value = "GMV1401220061"; ws.Cell(8, 4).Value = "件"; ws.Cell(8, 5).Value = 4m; ws.Cell(8, 6).Value = "PV-2026-06-00002"; ws.Cell(8, 7).Value = 2.0m;
            ws.Cell(9, 1).Value = "B库"; ws.Cell(9, 2).Value = "支架焊合"; ws.Cell(9, 3).Value = "GMV1401220061"; ws.Cell(9, 4).Value = "件"; ws.Cell(9, 5).Value = 6m; ws.Cell(9, 6).Value = "PV-2026-06-00002"; ws.Cell(9, 7).Value = 2.0m;
            ws.Cell(10, 1).Value = "合计"; ws.Cell(10, 5).Value = 20m;
            wb.SaveAs(purPath);
        }

        PurchaseImportPreview pPreview = await _purchaseImportService.PreviewImportAsync(purPath);
        Assert.Equal(3, pPreview.NewCount);
        Assert.Equal(0, pPreview.InvalidCount);
        await _purchaseImportService.CommitImportAsync(pPreview);

        // 3. 执行财务核算：空规格行与剥离后缀行均应精准匹配并核算成功！
        AccountingRunSummary run = await _accountingService.RunCalculationAsync(new AccountingRunFilter());
        Assert.Equal(3, run.CalculatedCount);

        IReadOnlyList<PurchaseDetailView> details = await _accountingService.QueryDetailsAsync(new PurchaseQueryFilter(Limit: 20));
        PurchaseDetailView ring = Assert.Single(details, d => d.Spec == string.Empty);
        Assert.Equal(50.00m, ring.GrossAmount); // 10 * 5.0
        Assert.Equal(2, details.Count(d => d.Spec == "GMV1401220061" && d.CalcStatus == CalcStatus.Calculated));
    }

    [Fact]
    public async Task P1_8_ConflictPriceManualResolution_P1_9_RefYearMonthFilter_And_P2_7_BatchWeightPatch()
    {
        await _initializer.InitializeAsync();
        Supplier sup = await _supplierService.CreateSupplierAsync("示例丙机械有限公司");

        // 同月内 2026-06-01~06-15 (10元) 和 2026-06-16~06-30 (12元) 两条规则 -> 引用单号 PV-2026-06 必触发 ConflictPrice
        long matId = (await _materialRepo.GetOrCreateAsync("CONF-001", "月中调价件", "件")).Id;
        long matWId = (await _materialRepo.GetOrCreateAsync("PATCH-W1", "缺重补录件", "件")).Id;
        long bId = await _batchRepo.CreateAsync(new ImportBatch { BatchNo = "MAT-CONF", BatchType = BatchType.Material, SourceFile = "m.xlsx", FileSha256 = "shaconf", ImportedAt = SqliteEnumMapper.NowIso() });
        await _materialRepo.InsertPriceRulesBatchAsync(
        [
            new MaterialPriceRule { SupplierId = sup.Id, MaterialId = matId, RawSpecText = "CONF-001", PricingMode = PricingMode.WeightCappedKg, DrawingWeight = 2.0m, UnitPrice = 10.0m, TaxRate = 0.13m, EffectiveFrom = new DateOnly(2026, 6, 1), EffectiveTo = new DateOnly(2026, 6, 15), ImportBatchId = bId, CreatedAt = SqliteEnumMapper.NowIso() },
            new MaterialPriceRule { SupplierId = sup.Id, MaterialId = matId, RawSpecText = "CONF-001", PricingMode = PricingMode.WeightCappedKg, DrawingWeight = 2.0m, UnitPrice = 12.0m, TaxRate = 0.13m, EffectiveFrom = new DateOnly(2026, 6, 16), EffectiveTo = new DateOnly(2026, 6, 30), ImportBatchId = bId, CreatedAt = SqliteEnumMapper.NowIso() },
            new MaterialPriceRule { SupplierId = sup.Id, MaterialId = matWId, RawSpecText = "PATCH-W1", PricingMode = PricingMode.WeightCappedKg, DrawingWeight = 1.5m, UnitPrice = 20.0m, TaxRate = 0.13m, EffectiveFrom = new DateOnly(2026, 1, 1), EffectiveTo = new DateOnly(2026, 12, 31), ImportBatchId = bId, CreatedAt = SqliteEnumMapper.NowIso() }
        ]);

        // 导入采购单：单据日期为 2026-12-20，但引用单号分别为 2026-06 和 2026-09
        string purPath = Path.Combine(_tempDir, "pur_p1_8_9.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            ws.Cell(1, 5).Value = "采购开单";
            ws.Cell(2, 7).Value = "日期"; ws.Cell(2, 8).Value = "2026-12-20";
            ws.Cell(2, 9).Value = "单号"; ws.Cell(2, 10).Value = "PK-2026-12-00801";
            ws.Cell(4, 1).Value = "单据类型"; ws.Cell(4, 2).Value = "估价冲回";
            ws.Cell(4, 3).Value = "供应商"; ws.Cell(4, 4).Value = "示例丙机械有限公司";
            string[] headers = ["仓库名称", "货品名称", "规格", "单位", "数量", "引用单号", "送货重量"];
            for (int c = 0; c < headers.Length; c++) ws.Cell(6, c + 1).Value = headers[c];
            ws.Cell(7, 1).Value = "公司仓库"; ws.Cell(7, 2).Value = "月中调价件"; ws.Cell(7, 3).Value = "CONF-001"; ws.Cell(7, 4).Value = "件"; ws.Cell(7, 5).Value = 10m; ws.Cell(7, 6).Value = "PV-2026-06-00010"; ws.Cell(7, 7).Value = 2.0m;
            ws.Cell(8, 1).Value = "公司仓库"; ws.Cell(8, 2).Value = "缺重补录件"; ws.Cell(8, 3).Value = "PATCH-W1"; ws.Cell(8, 4).Value = "件"; ws.Cell(8, 5).Value = 5m; ws.Cell(8, 6).Value = "PV-2026-09-00020"; // 送货重量留空
            ws.Cell(9, 1).Value = "合计"; ws.Cell(9, 5).Value = 15m;
            wb.SaveAs(purPath);
        }

        await _purchaseImportService.CommitImportAsync(await _purchaseImportService.PreviewImportAsync(purPath));
        AccountingRunSummary run = await _accountingService.RunCalculationAsync(new AccountingRunFilter());
        Assert.Equal(1, run.ConflictPriceCount);
        Assert.Equal(1, run.MissingWeightCount);

        // P1-8：获取候选规则并人工指定 12 元规则裁决
        IReadOnlyList<PurchaseDetailView> rows = await _accountingService.QueryDetailsAsync(new PurchaseQueryFilter(Limit: 20));
        PurchaseDetailView confItem = Assert.Single(rows, r => r.CalcStatus == CalcStatus.ConflictPrice);
        IReadOnlyList<MaterialPriceRuleView> candidates = await _accountingService.GetCandidateRulesForItemAsync(confItem.PurchaseItemId);
        Assert.Equal(2, candidates.Count);

        MaterialPriceRuleView chosen12 = Assert.Single(candidates, c => c.UnitPrice == 12.0m);
        PricingCalculationResult manualCalc = await _accountingService.ApplyManualPriceRuleAsync(confItem.PurchaseItemId, chosen12.RuleId);
        Assert.Equal(240.00m, manualCalc.GrossAmount); // 2.0 * 12.0 * 10

        // P2-7：通过 Excel 批量补录送货重量并自动重算
        string weightPatchFile = Path.Combine(_tempDir, "weight_patch.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("送货重量补录");
            ws.Cell(1, 1).Value = "单号"; ws.Cell(1, 2).Value = "引用单号"; ws.Cell(1, 3).Value = "货品名称"; ws.Cell(1, 4).Value = "规格"; ws.Cell(1, 5).Value = "送货重量";
            ws.Cell(2, 1).Value = "PK-2026-12-00801"; ws.Cell(2, 2).Value = "PV-2026-09-00020"; ws.Cell(2, 3).Value = "缺重补录件"; ws.Cell(2, 4).Value = "PATCH-W1"; ws.Cell(2, 5).Value = 1.400m;
            wb.SaveAs(weightPatchFile);
        }

        (int parsed, int updated, AccountingRunSummary patchRun, _) = await _accountingService.BatchImportDeliveryWeightsAsync(weightPatchFile);
        Assert.Equal(1, parsed);
        Assert.Equal(1, updated);
        Assert.Equal(1, patchRun.CalculatedCount);

        // P1-9：按引用单号业务年月 (RefYearMonth) 过滤，精确区分 2026-06 与 2026-09（即便两行单据日期同为 2026-12-20）
        IReadOnlyList<PurchaseDetailView> juneOnly = await _accountingService.QueryDetailsAsync(
            new PurchaseQueryFilter(RefYearMonthFrom: "2026-06", RefYearMonthTo: "2026-06", Limit: 20));
        Assert.Single(juneOnly);
        Assert.Equal("CONF-001", juneOnly[0].Spec);

        IReadOnlyList<PurchaseDetailView> septOnly = await _accountingService.QueryDetailsAsync(
            new PurchaseQueryFilter(RefYearMonthFrom: "2026-09", RefYearMonthTo: "2026-09", Limit: 20));
        Assert.Single(septOnly);
        Assert.Equal("PATCH-W1", septOnly[0].Spec);
    }

    [Fact]
    public async Task P1_3_UnconfirmAndUnlock_And_P2_5_HistoryDrillDownAndResolutionNote()
    {
        await _initializer.InitializeAsync();
        Supplier sup = await _supplierService.CreateSupplierAsync("示例丙机械有限公司");
        long matId = (await _materialRepo.GetOrCreateAsync("UNL-001", "解锁测试件", "件")).Id;
        long mbId = await _batchRepo.CreateAsync(new ImportBatch { BatchNo = "MAT-UNL", BatchType = BatchType.Material, SourceFile = "m.xlsx", FileSha256 = "shaunl", ImportedAt = SqliteEnumMapper.NowIso() });
        await _materialRepo.InsertPriceRulesBatchAsync(
        [
            new MaterialPriceRule { SupplierId = sup.Id, MaterialId = matId, RawSpecText = "UNL-001", PricingMode = PricingMode.WeightCappedKg, DrawingWeight = 2.0m, UnitPrice = 10.0m, TaxRate = 0.13m, EffectiveFrom = new DateOnly(2026, 1, 1), EffectiveTo = new DateOnly(2026, 12, 31), ImportBatchId = mbId, CreatedAt = SqliteEnumMapper.NowIso() }
        ]);

        string purPath = Path.Combine(_tempDir, "pur_unlock.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            ws.Cell(1, 5).Value = "采购开单";
            ws.Cell(2, 7).Value = "日期"; ws.Cell(2, 8).Value = "2026-12-03";
            ws.Cell(2, 9).Value = "单号"; ws.Cell(2, 10).Value = "PK-2026-12-00901";
            ws.Cell(4, 1).Value = "单据类型"; ws.Cell(4, 2).Value = "估价冲回";
            ws.Cell(4, 3).Value = "供应商"; ws.Cell(4, 4).Value = "示例丙机械有限公司";
            string[] headers = ["仓库名称", "货品名称", "规格", "单位", "数量", "引用单号", "送货重量"];
            for (int c = 0; c < headers.Length; c++) ws.Cell(6, c + 1).Value = headers[c];
            ws.Cell(7, 1).Value = "公司仓库"; ws.Cell(7, 2).Value = "解锁测试件"; ws.Cell(7, 3).Value = "UNL-001"; ws.Cell(7, 4).Value = "件"; ws.Cell(7, 5).Value = 10m; ws.Cell(7, 6).Value = "PV-2026-06-00901"; ws.Cell(7, 7).Value = 2.0m;
            ws.Cell(8, 1).Value = "合计"; ws.Cell(8, 5).Value = 10m;
            wb.SaveAs(purPath);
        }

        PurchaseImportCommitResult pCommit = await _purchaseImportService.CommitImportAsync(await _purchaseImportService.PreviewImportAsync(purPath));
        await _accountingService.RunCalculationAsync(new AccountingRunFilter());

        string supFile = Path.Combine(_tempDir, "sup_unlock.xlsx");
        await _formatACodec.ExportAsync(supFile,
        [
            new FormatAVoucherBlock("PK-2026-12-00901", new DateOnly(2026, 12, 3), "估价冲回", "示例丙机械有限公司", "INV-999", 200.00m,
            [
                new FormatAItemRow(1, "公司仓库", "解锁测试件", "UNL-001", "件", 10m, 20m, 176.99m, 0.13m, 23.01m, 200.00m, "PV-2026-06-00901", 2.0m, 2.0m, 10.0m, 0m)
            ])
        ]);

        // 使用 P1-9 按业务年月筛选进行对账（2026-06）
        ReconciliationRunOutcome outcome = await _reconciliationService.RunReconciliationAsync(new ReconciliationRunRequest(
            SupplierId: sup.Id,
            DateFrom: new DateOnly(2026, 6, 1),
            DateTo: new DateOnly(2026, 6, 30),
            SupplierFilePath: supFile,
            ToleranceAmount: 0m,
            FilterByRefYearMonth: true));

        Assert.Equal(1, outcome.Result.MatchedCount);
        (int locked, _) = await _reconciliationService.ConfirmAndLockSessionAsync(outcome);
        Assert.Equal(1, locked);
        Assert.False(await _purchaseRepo.CanRevertBatchAsync(pCommit.BatchId));

        // P2-5：历史对账会话明细下钻 & 差异处理备注持久化
        IReadOnlyList<ReconciliationItemHistoryView> historyItems = await _reconciliationService.GetSessionItemsAsync(outcome.Session.Id);
        ReconciliationItemHistoryView hi = Assert.Single(historyItems);
        await _reconciliationService.UpdateResolutionNoteAsync(hi.ItemId, "已电话核实发票无误");
        Assert.Equal("已电话核实发票无误", (await _reconciliationService.GetSessionItemsAsync(outcome.Session.Id))[0].ResolutionNote);

        // P1-3：反核销解锁（空原因必须报错；填原因后恢复 DRAFT 并解锁明细，批次重新可撤销）
        await Assert.ThrowsAsync<ArgumentException>(() => _reconciliationService.UnconfirmAndUnlockSessionAsync(outcome.Session.Id, outcome.Session.SessionNo, "   "));
        int unlocked = await _reconciliationService.UnconfirmAndUnlockSessionAsync(outcome.Session.Id, outcome.Session.SessionNo, "供应商作废重开发票");
        Assert.Equal(1, unlocked);

        ReconciliationSessionSummaryView sessionAfter = Assert.Single(await _reconciliationService.GetRecentSessionsAsync());
        Assert.Equal(ReconciliationSessionStatus.Draft, sessionAfter.Status);
        Assert.True(await _purchaseRepo.CanRevertBatchAsync(pCommit.BatchId));
    }

    [Fact]
    public async Task P1_12_StreamingExcelExportAndRead_P2_6_IssuesExport_And_P2_9_Fts5KeywordSearch()
    {
        await _initializer.InitializeAsync();

        // 1. P1-12：> 10,000 行平铺核算汇总自动触发 MiniExcel 流式导出，秒级完成且行数精准
        var manyRows = new List<PurchaseDetailView>(12_000);
        for (int i = 1; i <= 12_000; i++)
        {
            manyRows.Add(new PurchaseDetailView(
                i, 1, $"PK-2026-12-{i / 50 + 1:D5}", new DateOnly(2026, 12, 1), "估价冲回", "测试厂", null,
                "公司仓库", "流式测试件", $"STREAM-{i:D5}", "件", 10m, 1.5m, $"PV-2026-12-{i:D5}", "2026-12",
                CalcStatus.Calculated, ReconcileStatus.Unreconciled, false, 1.5m, 0m, false, 10m, "15", 0.13m,
                132.74m, 17.26m, 150.00m));
        }

        string streamingOut = Path.Combine(_tempDir, "streaming_12k.xlsx");
        var sw = Stopwatch.StartNew();
        await _flatExporter.ExportAsync(streamingOut, manyRows, new PurchaseTotalsSummary(12_000, 120_000m, 1_592_880.00m, 207_120.00m, 1_800_000.00m));
        sw.Stop();
        Assert.True(File.Exists(streamingOut));
        Assert.True(sw.ElapsedMilliseconds < 10_000, $"12,000 行流式导出耗时过长：{sw.ElapsedMilliseconds}ms");

        // 2. P1-12：验证 MaterialMasterParser MiniExcel 流式 SAX 读取通道与 ClosedXML 一致
        string streamingMat = Path.Combine(_tempDir, "streaming_mat.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            string[] h = ["供应商", "货品名称", "规格型号", "图纸重量/kg", "批准价格元/kg", "起始日期", "终止日期", "税率", "备注", "供应商  是否同意", "备注"];
            for (int c = 0; c < h.Length; c++) ws.Cell(1, c + 1).Value = h[c];
            ws.Cell(2, 1).Value = "示例乙机械"; ws.Cell(2, 2).Value = "流式零件"; ws.Cell(2, 3).Value = "SAX-001"; ws.Cell(2, 4).Value = 2.5m; ws.Cell(2, 5).Value = 10.5m; ws.Cell(2, 6).Value = "2026/01/01"; ws.Cell(2, 7).Value = "2026/12/31"; ws.Cell(2, 8).Value = "13%"; ws.Cell(2, 9).Value = "价格备注1"; ws.Cell(2, 10).Value = "是"; ws.Cell(2, 11).Value = "确认备注1";
            wb.SaveAs(streamingMat);
        }

        ParsedMaterialWorkbook saxParsed = MaterialMasterParser.ParseStreamingMiniExcel(streamingMat, CancellationToken.None);
        ParsedMaterialPriceRow saxRow = Assert.Single(saxParsed.Rows);
        Assert.Equal("SAX-001", saxRow.NormalizedSpecCode);
        Assert.Equal(2.5m, saxRow.DrawingWeight);
        Assert.Equal(10.5m, saxRow.UnitPrice);
        Assert.Equal(0.13m, saxRow.TaxRate);
        Assert.Equal("价格备注1", saxRow.PriceRemark);
        Assert.Equal("确认备注1", saxRow.ConfirmRemark);

        // 3. P2-6：异常/冲突清单导出（通过真实预检产出含 Invalid 行的预览）
        string invalidPurFile = Path.Combine(_tempDir, "invalid_pur.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            ws.Cell(1, 5).Value = "采购开单";
            ws.Cell(2, 7).Value = "日期"; ws.Cell(2, 8).Value = "2026-12-01";
            ws.Cell(2, 9).Value = "单号"; ws.Cell(2, 10).Value = "PK-2026-12-99999";
            ws.Cell(4, 3).Value = "供应商"; ws.Cell(4, 4).Value = "检索测试厂";
            string[] headers = ["仓库名称", "货品名称", "规格", "单位", "数量", "引用单号", "送货重量"];
            for (int c = 0; c < headers.Length; c++) ws.Cell(6, c + 1).Value = headers[c];
            ws.Cell(7, 1).Value = "仓库"; ws.Cell(7, 2).Value = "坏件"; ws.Cell(7, 3).Value = "BAD"; ws.Cell(7, 4).Value = "件"; ws.Cell(7, 5).Value = 0m; ws.Cell(7, 6).Value = "PV-2026-12-1";
            wb.SaveAs(invalidPurFile);
        }

        PurchaseImportPreview invalidPreview = await _purchaseImportService.PreviewImportAsync(invalidPurFile);
        string purIssueFile = Path.Combine(_tempDir, "pur_issues.xlsx");
        await _auxExcel.ExportPurchaseIssuesAsync(purIssueFile, invalidPreview);
        Assert.True(File.Exists(purIssueFile));

        // 4. P2-9：FTS5 trigram 关键词检索（>=3 字符走倒排索引 + <3 字符兼容短关键词 + 带连字符单号）
        Supplier sup = await _supplierService.CreateSupplierAsync("检索测试厂");
        long batchId = await _batchRepo.CreateAsync(new ImportBatch { BatchNo = "FTS-B1", BatchType = BatchType.Purchase, SourceFile = "f.xlsx", FileSha256 = "shafts", ImportedAt = SqliteEnumMapper.NowIso() });
        string now = SqliteEnumMapper.NowIso();
        await _purchaseRepo.BulkInsertVouchersAndItemsAsync(
        [
            (
                new PurchaseVoucher { DocNo = "PK-2026-12-77889", DocDate = new DateOnly(2026, 12, 1), SupplierId = sup.Id, FirstBatchId = batchId, CreatedAt = now, UpdatedAt = now },
                [
                    new PurchaseItem { ImportBatchId = batchId, LineOrder = 1, SourceRowNo = 1, MaterialName = "特种液压抱箍焊合", Spec = "GMV99887766A", Unit = "件", Quantity = 5m, DeliveryWeight = 1m, RefDocNo = "PV-2026-08-55667", RefYearMonth = "2026-08", BusinessKey = "PK-2026-12-77889|PV-2026-08-55667|特种液压抱箍焊合|GMV99887766A", ContentFingerprint = "fp1", CreatedAt = now, UpdatedAt = now }
                ]
            )
        ]);

        Assert.Single(await _purchaseRepo.QueryDetailsAsync(new PurchaseQueryFilter(Keyword: "抱箍焊合")));
        Assert.Single(await _purchaseRepo.QueryDetailsAsync(new PurchaseQueryFilter(Keyword: "998877")));
        Assert.Single(await _purchaseRepo.QueryDetailsAsync(new PurchaseQueryFilter(Keyword: "PK-2026-12-77889")));
        Assert.Single(await _purchaseRepo.QueryDetailsAsync(new PurchaseQueryFilter(Keyword: "55667")));
        Assert.Single(await _purchaseRepo.QueryDetailsAsync(new PurchaseQueryFilter(Keyword: "抱箍"))); // <3 字符降级 LIKE
    }

    [Fact]
    public async Task RemarkDrivenPricing_KgFormat_EmptyQuantityFormat_AndOtherFormatPreviewPromptAndOverride()
    {
        await _initializer.InitializeAsync();
        await _supplierService.CreateSupplierAsync("示例甲橡塑科技有限公司");

        // 1. 导入物料价格表（不含「计价方式」列，同时含图纸重量>0的称重件与图纸重量为空/0的按数量件）
        string matFile = Path.Combine(_tempDir, "mat_remark_pricing.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            string[] h = ["供应商", "货品名称", "规格型号", "图纸重量/kg", "批准价格元/kg", "起始日期", "终止日期", "税率"];
            for (int c = 0; c < h.Length; c++) ws.Cell(1, c + 1).Value = h[c];

            // KG-OVER：图重 1.00kg，公斤价 10.00
            ws.Cell(2, 1).Value = "示例甲橡塑科技有限公司"; ws.Cell(2, 2).Value = "重型支架"; ws.Cell(2, 3).Value = "KG-OVER"; ws.Cell(2, 4).Value = 1.00m; ws.Cell(2, 5).Value = 10.00m; ws.Cell(2, 6).Value = "2026/01/01"; ws.Cell(2, 7).Value = "2026/12/31"; ws.Cell(2, 8).Value = "13%";
            // KG-UNDER：图重 1.00kg，公斤价 10.00
            ws.Cell(3, 1).Value = "示例甲橡塑科技有限公司"; ws.Cell(3, 2).Value = "轻型支架"; ws.Cell(3, 3).Value = "KG-UNDER"; ws.Cell(3, 4).Value = 1.00m; ws.Cell(3, 5).Value = 10.00m; ws.Cell(3, 6).Value = "2026/01/01"; ws.Cell(3, 7).Value = "2026/12/31"; ws.Cell(3, 8).Value = "13%";
            // QTY-EMPTY：图纸重量为空（自动兼容按数量），批准单价 5.50
            ws.Cell(4, 1).Value = "示例甲橡塑科技有限公司"; ws.Cell(4, 2).Value = "硅胶条"; ws.Cell(4, 3).Value = "QTY-EMPTY"; ws.Cell(4, 4).Value = ""; ws.Cell(4, 5).Value = 5.50m; ws.Cell(4, 6).Value = "2026/01/01"; ws.Cell(4, 7).Value = "2026/12/31"; ws.Cell(4, 8).Value = "13%";
            // QTY-OTHER：备注为「硅胶胶条」，图重 0，单价 3.00
            ws.Cell(5, 1).Value = "示例甲橡塑科技有限公司"; ws.Cell(5, 2).Value = "胶条"; ws.Cell(5, 3).Value = "QTY-OTHER"; ws.Cell(5, 4).Value = 0m; ws.Cell(5, 5).Value = 3.00m; ws.Cell(5, 6).Value = "2026/01/01"; ws.Cell(5, 7).Value = "2026/12/31"; ws.Cell(5, 8).Value = "13%";
            // OVR-KG：备注为「约1.5公斤」，图重 1.50，单价 10.00（预检中将人工切换为按公斤计价）
            ws.Cell(6, 1).Value = "示例甲橡塑科技有限公司"; ws.Cell(6, 2).Value = "待确认支架"; ws.Cell(6, 3).Value = "OVR-KG"; ws.Cell(6, 4).Value = 1.50m; ws.Cell(6, 5).Value = 10.00m; ws.Cell(6, 6).Value = "2026/01/01"; ws.Cell(6, 7).Value = "2026/12/31"; ws.Cell(6, 8).Value = "13%";
            wb.SaveAs(matFile);
        }

        MaterialImportPreview matPreview = await _materialImportService.PreviewImportAsync(matFile);
        Assert.Equal(0, matPreview.InvalidCount);
        await _materialImportService.CommitImportAsync(matPreview);

        // 2. 构造真实附件 1 格式采购开单（无「送货重量」列，仅含「备注」列）
        string purFile = Path.Combine(_tempDir, "pur_remark_pricing.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            ws.Cell(1, 6).Value = "采购开单";
            ws.Cell(2, 8).Value = "日期"; ws.Cell(2, 9).Value = "2026-12-18";
            ws.Cell(2, 10).Value = "单号"; ws.Cell(2, 11).Value = "PK-2026-12-00777";
            ws.Cell(4, 1).Value = "单据类型"; ws.Cell(4, 2).Value = "估价冲回";
            ws.Cell(4, 3).Value = "供应商"; ws.Cell(4, 4).Value = "示例甲橡塑科技有限公司";

            string[] headers = ["仓库名称", "货品名称", "规格", "单位", "数量", "单价", "税率", "税款", "货款", "引用单号", "备注", "附项"];
            for (int c = 0; c < headers.Length; c++) ws.Cell(6, c + 1).Value = headers[c];

            // 行 7：备注「1.2Kg/件」-> 提取送货重量 1.2kg、按公斤封顶计价（超重 1.2 > 1.0 -> 封顶 1.0、偏差 0）
            ws.Cell(7, 1).Value = "公司仓库"; ws.Cell(7, 2).Value = "重型支架"; ws.Cell(7, 3).Value = "KG-OVER"; ws.Cell(7, 4).Value = "件"; ws.Cell(7, 5).Value = 10m; ws.Cell(7, 10).Value = "PV-2026-06-00001"; ws.Cell(7, 11).Value = "1.2Kg/件";
            // 行 8：备注「0.85kg/件」-> 提取送货重量 0.85kg、按公斤封顶计价（偏轻 0.85 < 1.0 -> 偏差 -0.15）
            ws.Cell(8, 1).Value = "公司仓库"; ws.Cell(8, 2).Value = "轻型支架"; ws.Cell(8, 3).Value = "KG-UNDER"; ws.Cell(8, 4).Value = "件"; ws.Cell(8, 5).Value = 20m; ws.Cell(8, 10).Value = "PV-2026-06-00002"; ws.Cell(8, 11).Value = "0.85kg/件";
            // 行 9：备注为空 -> 按数量计价（5.50 * 100 = 550.00）
            ws.Cell(9, 1).Value = "公司仓库"; ws.Cell(9, 2).Value = "硅胶条"; ws.Cell(9, 3).Value = "QTY-EMPTY"; ws.Cell(9, 4).Value = "米"; ws.Cell(9, 5).Value = 100m; ws.Cell(9, 10).Value = "PV-2026-06-00003"; ws.Cell(9, 11).Value = "";
            // 行 10：备注为其他格式「硅胶胶条」-> 预检提示，默认按数量计价（3.00 * 50 = 150.00）
            ws.Cell(10, 1).Value = "公司仓库"; ws.Cell(10, 2).Value = "胶条"; ws.Cell(10, 3).Value = "QTY-OTHER"; ws.Cell(10, 4).Value = "米"; ws.Cell(10, 5).Value = 50m; ws.Cell(10, 10).Value = "PV-2026-06-00004"; ws.Cell(10, 11).Value = "硅胶胶条";
            // 行 11：备注为其他格式「约1.5公斤」-> 预检提示，并测试预检人工覆盖切换为「按公斤计价」
            ws.Cell(11, 1).Value = "公司仓库"; ws.Cell(11, 2).Value = "待确认支架"; ws.Cell(11, 3).Value = "OVR-KG"; ws.Cell(11, 4).Value = "件"; ws.Cell(11, 5).Value = 10m; ws.Cell(11, 10).Value = "PV-2026-06-00005"; ws.Cell(11, 11).Value = "约1.5公斤";
            ws.Cell(12, 1).Value = "合计"; ws.Cell(12, 5).Value = 190m;
            wb.SaveAs(purFile);
        }

        // 3. 验证导入预检：识别 2 条非标准备注并输出显著提示；标准「1.2Kg/件」与空备注零误报
        PurchaseImportPreview preview = await _purchaseImportService.PreviewImportAsync(purFile);
        Assert.Equal(5, preview.NewCount);
        Assert.Equal(0, preview.InvalidCount);
        Assert.Equal(2, preview.RemarkWarningCount);
        Assert.Contains(preview.Warnings, w => w.Contains("【备注格式提示】") && w.Contains("硅胶胶条"));

        PurchasePreviewItem pOver = Assert.Single(preview.Items, i => i.Spec == "KG-OVER");
        Assert.Equal(PricingMode.WeightCappedKg, pOver.InferredPricingMode);
        Assert.Equal(1.2m, pOver.DeliveryWeight);
        Assert.Null(pOver.RemarkWarning);

        PurchasePreviewItem pEmpty = Assert.Single(preview.Items, i => i.Spec == "QTY-EMPTY");
        Assert.Equal(PricingMode.FixedUnitPrice, pEmpty.InferredPricingMode);
        Assert.Null(pEmpty.DeliveryWeight);
        Assert.Null(pEmpty.RemarkWarning);

        PurchasePreviewItem pOther = Assert.Single(preview.Items, i => i.Spec == "QTY-OTHER");
        Assert.Equal(RemarkPricingKind.UnrecognizedFormat, pOther.RemarkPricingKind);
        Assert.Equal(PricingMode.FixedUnitPrice, pOther.InferredPricingMode);
        Assert.False(string.IsNullOrWhiteSpace(pOther.RemarkWarning));

        PurchasePreviewItem pOverride = Assert.Single(preview.Items, i => i.Spec == "OVR-KG");
        Assert.False(string.IsNullOrWhiteSpace(pOverride.RemarkWarning));

        // 验证异常清单导出也包含备注提示行
        string issuePath = Path.Combine(_tempDir, "remark_issues.xlsx");
        await _auxExcel.ExportPurchaseIssuesAsync(issuePath, preview);
        using (var wbCheck = new XLWorkbook(issuePath))
        {
            // 表头 + 2 条备注提示行 = 3 行
            Assert.Equal(3, wbCheck.Worksheets.First().RangeUsed()!.RowCount());
        }

        // 4. 提交入库（将 OVR-KG 人工切换为按公斤计价），然后执行全量财务核算
        var overrides = new Dictionary<string, PricingMode>
        {
            [pOverride.BusinessKey] = PricingMode.WeightCappedKg
        };
        await _purchaseImportService.CommitImportAsync(preview, pricingModeOverrides: overrides);

        AccountingRunSummary run = await _accountingService.RunCalculationAsync(new AccountingRunFilter());
        Assert.Equal(4, run.CalculatedCount);
        Assert.Equal(1, run.OverweightCappedCount); // KG-OVER
        Assert.Equal(1, run.MissingWeightCount);    // OVR-KG（人工指定公斤计价但缺实重）

        IReadOnlyList<PurchaseDetailView> details = await _accountingService.QueryDetailsAsync(new PurchaseQueryFilter(Limit: 20));

        PurchaseDetailView dOver = Assert.Single(details, d => d.Spec == "KG-OVER");
        Assert.Equal(PricingMode.WeightCappedKg, dOver.AppliedPricingMode);
        Assert.Equal(1.2m, dOver.DeliveryWeight);
        Assert.Equal(0m, dOver.UnitWeightDeviation);
        Assert.True(dOver.IsOverweightCapped);
        Assert.Equal(100.00m, dOver.GrossAmount); // min(1.2, 1.0) * 10 * 10

        PurchaseDetailView dUnder = Assert.Single(details, d => d.Spec == "KG-UNDER");
        Assert.Equal(PricingMode.WeightCappedKg, dUnder.AppliedPricingMode);
        Assert.Equal(0.85m, dUnder.DeliveryWeight);
        Assert.Equal(-0.15m, dUnder.UnitWeightDeviation);
        Assert.Equal(170.00m, dUnder.GrossAmount); // 0.85 * 10 * 20

        PurchaseDetailView dEmpty = Assert.Single(details, d => d.Spec == "QTY-EMPTY");
        Assert.Equal(PricingMode.FixedUnitPrice, dEmpty.AppliedPricingMode);
        Assert.Null(dEmpty.UnitWeightDeviation);
        Assert.Equal(550.00m, dEmpty.GrossAmount); // 5.50 * 100

        PurchaseDetailView dOther = Assert.Single(details, d => d.Spec == "QTY-OTHER");
        Assert.Equal(PricingMode.FixedUnitPrice, dOther.AppliedPricingMode);
        Assert.Equal("硅胶胶条", dOther.Remark);
        Assert.Equal(150.00m, dOther.GrossAmount); // 3.00 * 50

        PurchaseDetailView dOverride = Assert.Single(details, d => d.Spec == "OVR-KG");
        Assert.Equal(CalcStatus.MissingWeight, dOverride.CalcStatus);
        Assert.Equal(PricingMode.WeightCappedKg, dOverride.ItemPricingMode);
    }

    [Fact]
    public async Task BackupRestore_RejectsSelfRestore_EmptyFile_AndWrongSchema()
    {
        await _initializer.InitializeAsync();
        string dbPath = _connectionFactory.DatabasePath;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _backupService.RestoreFromBackupAsync(dbPath));

        string emptyFile = Path.Combine(_tempDir, "empty.db");
        await File.WriteAllBytesAsync(emptyFile, []);
        await Assert.ThrowsAnyAsync<Exception>(() => _backupService.RestoreFromBackupAsync(emptyFile));

        string foreignDb = Path.Combine(_tempDir, "foreign.db");
        await using (var conn = new SqliteConnection($"Data Source={foreignDb};Pooling=False"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("CREATE TABLE unrelated (id INTEGER PRIMARY KEY); PRAGMA user_version = 1;");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => _backupService.RestoreFromBackupAsync(foreignDb));

        string futureDb = Path.Combine(_tempDir, "future.db");
        await using (var conn = new SqliteConnection($"Data Source={futureDb};Pooling=False"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("CREATE TABLE app_settings (k TEXT); CREATE TABLE suppliers (id INTEGER); CREATE TABLE purchase_items (id INTEGER); PRAGMA user_version = 99;");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => _backupService.RestoreFromBackupAsync(futureDb));
    }

    [Fact]
    public async Task ExcelParsers_HandleSpacedTotal_HiddenSheet_FormulaError_AndStrictDateSerials()
    {
        Assert.False(ExcelCellHelper.TryParseDateNumber(2026, out _));
        Assert.False(ExcelCellHelper.TryParseDateNumber(1, out _));
        Assert.True(ExcelCellHelper.TryParseDateNumber(new DateTime(2026, 5, 1).ToOADate(), out DateOnly validDate));
        Assert.Equal(new DateOnly(2026, 5, 1), validDate);
        Assert.False(ExcelCellHelper.TryParseDateString("10:30", out _));
        Assert.False(ExcelCellHelper.TryParseDateString("2026-01", out _));

        string purPath = Path.Combine(_tempDir, "dirty_purchase.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("正式单据");
            ws.Cell(1, 1).Value = "采购开单";
            ws.Cell(2, 1).Value = "日期"; ws.Cell(2, 2).Value = "2026-08-10";
            ws.Cell(2, 3).Value = "单号"; ws.Cell(2, 4).Value = "PK-DIRTY-001";
            ws.Cell(3, 1).Value = "单据类型"; ws.Cell(3, 2).Value = "采购入库单";
            ws.Cell(4, 1).Value = "供应商"; ws.Cell(4, 2).Value = "示例甲橡塑科技有限公司";
            ws.Cell(5, 1).Value = "仓库名称"; ws.Cell(5, 2).Value = "货品名称"; ws.Cell(5, 3).Value = "规格"; ws.Cell(5, 4).Value = "数量"; ws.Cell(5, 5).Value = "送货重量";
            ws.Cell(6, 1).Value = "主仓"; ws.Cell(6, 2).Value = "密封件"; ws.Cell(6, 3).Value = "MF-01"; ws.Cell(6, 4).Value = 10m; ws.Cell(6, 5).FormulaA1 = "1/0";
            // 带空格合计行不应被误认成明细行
            ws.Cell(7, 1).Value = "合  计："; ws.Cell(7, 4).Value = 10m;

            IXLWorksheet hidden = wb.Worksheets.Add("作废底稿");
            hidden.Visibility = XLWorksheetVisibility.Hidden;
            hidden.Cell(1, 1).Value = "采购开单";
            wb.SaveAs(purPath);
        }

        var parser = new ThirdPartyVoucherBlockParser();
        ParsedPurchaseWorkbook parsed = await parser.ParseAsync(purPath);
        Assert.Contains(parsed.FileWarnings, w => w.Contains("作废底稿"));
        ParsedPurchaseVoucherBlock v = Assert.Single(parsed.Vouchers);
        Assert.Equal("采购入库单", v.DocType);
        Assert.Single(v.Items);
        Assert.NotNull(v.Items[0].ValidationError); // 公式错误应优雅记为行校验错误而非抛出 InvalidCastException
    }
}
