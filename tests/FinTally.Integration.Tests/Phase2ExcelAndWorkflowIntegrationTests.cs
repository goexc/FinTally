using ClosedXML.Excel;
using FinTally.Application.Abstractions;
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
        Supplier canonical = await _supplierRepo.GetOrCreateByCanonicalNameAsync("示例乙机械有限公司");

        string matFile = Path.Combine(_tempDir, "material_attachment2.xlsx");
        CreateAttachment2MaterialWorkbook(matFile);

        // 1. 预检：识别简称“示例乙机械”并自动推荐绑定到“示例乙机械有限公司”
        MaterialImportPreview preview = await _materialImportService.PreviewImportAsync(matFile);
        Assert.True(preview.CanCommit);
        Assert.Equal(5, preview.TotalCount);
        Assert.Equal(1, preview.VoidedCount);       // RMV1306030006作废
        Assert.Equal(1, preview.PendingPriceCount); // 空批准价格行
        Assert.Equal(0, preview.InvalidCount);
        Assert.False(preview.RangeCheckReport.HasConflicts);

        UnresolvedSupplierItem unresolved = Assert.Single(preview.UnresolvedSuppliers);
        Assert.Equal("示例乙机械", unresolved.RawAliasName);
        Assert.Equal(canonical.Id, unresolved.SuggestedSupplierId);

        // 验证含“/一次性结算”产生人工提醒，双同名备注列各自正确分离
        ParsedMaterialPriceRow specialRow = Assert.Single(preview.Rows, r => r.RawSpecText == "GMV1401220061/一次性结算");
        Assert.NotNull(specialRow.AdvisoryWarning);
        Assert.Equal("价格备注J", specialRow.PriceRemark);
        Assert.Equal("确认备注M", specialRow.ConfirmRemark);

        // 2. 提交并绑定简称映射
        var resolutions = new Dictionary<string, SupplierResolutionChoice>(StringComparer.OrdinalIgnoreCase)
        {
            ["示例乙机械"] = new SupplierResolutionChoice("示例乙机械", canonical.Id, null)
        };
        MaterialImportCommitResult commit = await _materialImportService.CommitImportAsync(preview, resolutions);
        Assert.Equal(5, commit.InsertedRules);
        Assert.Equal(1, commit.VoidedRecorded);

        // 验证简称“示例乙机械”已持久化绑定至全称，且不同版本 GMV1401220051 / GMV1401220051a 均独立入库
        Supplier? viaAlias = await _supplierRepo.FindByNameOrAliasAsync("示例乙机械");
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
    public async Task FormatA_MultiVoucherVerticalExport_AndRoundTripParse_WithExact2Decimals()
    {
        await _initializer.InitializeAsync();

        // 准备 2 张已核算单据验证格式 A 纵向导出与回读零误差
        PricingCalculationResult calc1 = PricingCalculator.Calculate(
            new PricingCalculationInput(PricingMode.WeightCappedKg, 37m, 2.62m, 2.50m, 10.55m, 0.13m));
        PricingCalculationResult calc2 = PricingCalculator.Calculate(
            new PricingCalculationInput(PricingMode.WeightCappedKg, 100m, 2.345m, 2.50m, 11.125m, 0.13m));

        var blocks = new List<FormatAVoucherBlock>
        {
            new(
                DocNo: "PK-2026-12-00008",
                DocDate: new DateOnly(2026, 12, 3),
                DocType: "估价冲回",
                SupplierName: "示例丙机械有限公司",
                InvoiceNo: "16269241",
                DeclaredGrossTotal: calc1.GrossAmount,
                Items:
                [
                    new FormatAItemRow(1, "公司仓库", "抱箍焊合", "RGV3306010006", "件", 37m,
                        calc1.ComputedUnitPrice, calc1.NetAmount, 0.13m, calc1.TaxAmount, calc1.GrossAmount,
                        "PV-2026-04-00161", 2.62m, calc1.AppliedDrawingWeight, calc1.AppliedUnitPrice, calc1.UnitWeightDeviation)
                ]),
            new(
                DocNo: "PK-2026-12-00009",
                DocDate: new DateOnly(2026, 12, 5),
                DocType: "估价冲回",
                SupplierName: "示例乙机械有限公司",
                InvoiceNo: "16269999",
                DeclaredGrossTotal: calc2.GrossAmount,
                Items:
                [
                    new FormatAItemRow(1, "公司仓库", "电机支座焊合", "RMV1306030006", "件", 100m,
                        calc2.ComputedUnitPrice, calc2.NetAmount, 0.13m, calc2.TaxAmount, calc2.GrossAmount,
                        "PV-2026-08-00626", calc2.BillableUnitWeight, calc2.AppliedDrawingWeight, calc2.AppliedUnitPrice, calc2.UnitWeightDeviation)
                ])
        };

        string outPath = Path.Combine(_tempDir, "format_a_multi.xlsx");
        await _formatACodec.ExportAsync(outPath, blocks);

        // 验证 Excel 数字格式统一为 2 位小数（金额 #,##0.00、度量 0.##）
        using (var wbCheck = new XLWorkbook(outPath))
        {
            IXLWorksheet ws = wbCheck.Worksheets.First();
            Assert.Equal("0.##", ws.Cell(5, 5).Style.NumberFormat.Format);
            Assert.Equal("0.##", ws.Cell(5, 6).Style.NumberFormat.Format);
            Assert.Equal("#,##0.00", ws.Cell(5, 7).Style.NumberFormat.Format);
            Assert.Equal("0.##%", ws.Cell(5, 8).Style.NumberFormat.Format);
            Assert.Equal("#,##0.00", ws.Cell(5, 9).Style.NumberFormat.Format);
            Assert.Equal("#,##0.00", ws.Cell(5, 10).Style.NumberFormat.Format);
            Assert.Equal("0.##", ws.Cell(5, 12).Style.NumberFormat.Format);
            Assert.Equal("#,##0.00", ws.Cell(3, 11).Style.NumberFormat.Format);
        }

        // 回读验证 2 张纵向拼接单据与所有 2 位金额、负零偏差完全一致
        ParsedFormatAWorkbook parsed = await _formatACodec.ParseAsync(outPath);
        Assert.Empty(parsed.Warnings);
        Assert.Equal(2, parsed.Vouchers.Count);

        FormatAVoucherBlock v1 = parsed.Vouchers[0];
        Assert.Equal("PK-2026-12-00008", v1.DocNo);
        Assert.Equal("16269241", v1.InvoiceNo);
        Assert.Equal(976.06m, v1.DeclaredGrossTotal);
        FormatAItemRow i1 = Assert.Single(v1.Items);
        Assert.Equal(0m, i1.UnitWeightDeviation); // 超重归零
        Assert.Equal(863.77m, i1.NetAmount);
        Assert.Equal(0.13m, i1.TaxRate);
        Assert.Equal(112.29m, i1.TaxAmount);
        Assert.Equal(976.06m, i1.GrossAmount);

        FormatAVoucherBlock v2 = parsed.Vouchers[1];
        Assert.Equal("PK-2026-12-00009", v2.DocNo);
        Assert.Equal(2616.00m, v2.DeclaredGrossTotal);
        FormatAItemRow i2 = Assert.Single(v2.Items);
        Assert.Equal(-0.15m, i2.UnitWeightDeviation); // 偏轻为负值（2.35 - 2.50）
        Assert.Equal(2.35m, i2.DeliveryWeight);
        Assert.Equal(11.13m, i2.PricePerKg);
        Assert.Equal(2315.04m, i2.NetAmount);
        Assert.Equal(0.13m, i2.TaxRate);
        Assert.Equal(300.96m, i2.TaxAmount);
        Assert.Equal(2616.00m, i2.GrossAmount);

        // 顺带验证空白模板生成器生成的两类模板都能被各自解析器干净读取，且不含真实客户名称（脱敏示例数据）
        string matTpl = Path.Combine(_tempDir, "tpl_material.xlsx");
        string purTpl = Path.Combine(_tempDir, "tpl_purchase.xlsx");
        await _templateGenerator.GenerateMaterialTemplateAsync(matTpl);
        await _templateGenerator.GeneratePurchaseSampleTemplateAsync(purTpl);

        ParsedMaterialWorkbook matTplParsed = await _materialParser.ParseAsync(matTpl);
        Assert.Equal(2, matTplParsed.Rows.Count);
        Assert.All(matTplParsed.Rows, r => Assert.Null(r.ValidationError));
        Assert.All(matTplParsed.Rows, r =>
        {
            Assert.Contains("示例", r.SupplierRawName);
            Assert.DoesNotContain("盛" + "祥", r.SupplierRawName);
            Assert.DoesNotContain("兴" + "伟", r.SupplierRawName);
            Assert.DoesNotContain("吉" + "昶", r.SupplierRawName);
        });

        ParsedFormatAWorkbook purStdParsed = await _formatACodec.ParseAsync(purTpl);
        Assert.Empty(purStdParsed.Warnings);
        FormatAVoucherBlock stdVoucher = Assert.Single(purStdParsed.Vouchers);
        Assert.Equal("PK-2026-12-00001", stdVoucher.DocNo);
        Assert.Contains("示例", stdVoucher.SupplierName);
        Assert.DoesNotContain("盛" + "祥", stdVoucher.SupplierName);
        Assert.DoesNotContain("兴" + "伟", stdVoucher.SupplierName);
        Assert.Equal(2677.00m, stdVoucher.DeclaredGrossTotal);
        Assert.Equal(2, stdVoucher.Items.Count);
        Assert.Equal(-0.04m, stdVoucher.Items[0].UnitWeightDeviation);
        Assert.Equal(0.13m, stdVoucher.Items[0].TaxRate);
        Assert.Equal(1477.00m, stdVoucher.Items[0].GrossAmount);
        Assert.Equal(0m, stdVoucher.Items[1].UnitWeightDeviation);
        Assert.Equal(0.13m, stdVoucher.Items[1].TaxRate);
        Assert.Equal(1200.00m, stdVoucher.Items[1].GrossAmount);

        ParsedPurchaseWorkbook purTplParsed = await _purchaseParser.ParseAsync(purTpl);
        Assert.Single(purTplParsed.Vouchers);
        Assert.Equal(2, purTplParsed.Vouchers[0].Items.Count);
    }

    [Fact]
    public async Task DateFormat_Standardization_ExcelDateYyyyMmDd_AndLegacyImportNormalization()
    {
        // 1. 物料模板：下发日期(B)、起始日期(H)、终止日期(I)、同意时间(L) 均为 Excel 日期类型且格式 yyyy-mm-dd
        string matTpl = Path.Combine(_tempDir, "std_tpl_material.xlsx");
        await _templateGenerator.GenerateMaterialTemplateAsync(matTpl);
        using (var wb = new XLWorkbook(matTpl))
        {
            IXLWorksheet ws = wb.Worksheets.First();
            foreach (int col in new[] { 2, 8, 9, 12 })
            {
                Assert.Equal("yyyy-mm-dd", ws.Column(col).Style.NumberFormat.Format);
                for (int r = 2; r <= 3; r++)
                {
                    IXLCell c = ws.Cell(r, col);
                    Assert.Equal(XLDataType.DateTime, c.DataType);
                    Assert.Equal("yyyy-mm-dd", c.Style.NumberFormat.Format);
                }
            }

            Assert.Equal(new DateTime(2026, 1, 5), ws.Cell(2, 2).GetDateTime());
            Assert.Equal(new DateTime(2026, 1, 1), ws.Cell(2, 8).GetDateTime());
            Assert.Equal(new DateTime(2026, 12, 31), ws.Cell(2, 9).GetDateTime());
            Assert.Equal(new DateTime(2026, 1, 6), ws.Cell(2, 12).GetDateTime());
        }

        // 同时验证 ClosedXML 与 MiniExcel 双通道都能无损回读物料模板并归一化 AgreedAt 为 YYYY-MM-DD
        ParsedMaterialWorkbook matTplClosedXml = await _materialParser.ParseAsync(matTpl);
        ParsedMaterialWorkbook matTplMiniExcel = MaterialMasterParser.ParseStreamingMiniExcel(matTpl, CancellationToken.None);
        Assert.Equal(2, matTplClosedXml.Rows.Count);
        Assert.Equal(2, matTplMiniExcel.Rows.Count);
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(new DateOnly(2026, 1, 5), matTplClosedXml.Rows[i].IssueDate);
            Assert.Equal(new DateOnly(2026, 1, 1), matTplClosedXml.Rows[i].EffectiveFrom);
            Assert.Equal(new DateOnly(2026, 12, 31), matTplClosedXml.Rows[i].EffectiveTo);
            Assert.Equal("2026-01-06", matTplClosedXml.Rows[i].AgreedAt);

            Assert.Equal(matTplClosedXml.Rows[i].IssueDate, matTplMiniExcel.Rows[i].IssueDate);
            Assert.Equal(matTplClosedXml.Rows[i].EffectiveFrom, matTplMiniExcel.Rows[i].EffectiveFrom);
            Assert.Equal(matTplClosedXml.Rows[i].EffectiveTo, matTplMiniExcel.Rows[i].EffectiveTo);
            Assert.Equal(matTplClosedXml.Rows[i].AgreedAt, matTplMiniExcel.Rows[i].AgreedAt);
        }

        // 2. 标准采购开单示例模板：日期单元格 B2 为 Excel 日期类型且格式 yyyy-mm-dd
        string purTpl = Path.Combine(_tempDir, "std_tpl_purchase.xlsx");
        await _templateGenerator.GeneratePurchaseSampleTemplateAsync(purTpl);
        using (var wb = new XLWorkbook(purTpl))
        {
            IXLWorksheet ws = wb.Worksheets.First();
            Assert.Equal("采购开单", ws.Name);
            IXLCell dateCell = ws.Cell(2, 2);
            Assert.Equal(XLDataType.DateTime, dateCell.DataType);
            Assert.Equal("yyyy-mm-dd", dateCell.Style.NumberFormat.Format);
            Assert.Equal(new DateTime(2026, 12, 18), dateCell.GetDateTime());
        }

        // 3. 格式 A 导出：日期单元格 B2 为 Excel 日期类型且格式 yyyy-mm-dd，并可无损回读
        string formatAPath = Path.Combine(_tempDir, "std_format_a.xlsx");
        await _formatACodec.ExportAsync(formatAPath,
        [
            new FormatAVoucherBlock(
                "PK-2026-01-00001", new DateOnly(2026, 1, 1), "估价冲回", "测试厂", "INV-01", 100.00m,
                [new FormatAItemRow(1, "公司仓库", "测试件", "SP-01", "件", 10m, 10m, 88.50m, 0.13m, 11.50m, 100.00m, "PV-2026-01-00001", 1.0m, 1.0m, 10.0m, 0m)])
        ]);
        using (var wb = new XLWorkbook(formatAPath))
        {
            IXLCell dateCell = wb.Worksheets.First().Cell(2, 2);
            Assert.Equal(XLDataType.DateTime, dateCell.DataType);
            Assert.Equal("yyyy-mm-dd", dateCell.Style.NumberFormat.Format);
            Assert.Equal(new DateTime(2026, 1, 1), dateCell.GetDateTime());
        }
        ParsedFormatAWorkbook formatAParsed = await _formatACodec.ParseAsync(formatAPath);
        Assert.Equal(new DateOnly(2026, 1, 1), Assert.Single(formatAParsed.Vouchers).DocDate);

        // 4. 核算平铺表导出：ClosedXML 与 MiniExcel 流式通道均为 Excel 日期类型 + yyyy-mm-dd 格式
        var flatExporter = new AccountingFlatExcelExporter();
        var sampleDetails = new List<PurchaseDetailView>
        {
            new(1, 1, "PK-2026-03-00001", new DateOnly(2026, 3, 15), "估价冲回", "测试厂", null,
                "公司仓库", "测试件", "SP-01", "件", 10m, 1.0m, "PV-2026-03-00001", "2026-03",
                CalcStatus.Calculated, ReconcileStatus.Unreconciled, false, 1.0m, 0m, false, 10m, "10", 0.13m,
                88.50m, 11.50m, 100.00m)
        };
        var sampleTotals = new PurchaseTotalsSummary(1, 10m, 88.50m, 11.50m, 100.00m);

        string flatClosedXmlPath = Path.Combine(_tempDir, "std_flat_closedxml.xlsx");
        await flatExporter.ExportAsync(flatClosedXmlPath, sampleDetails, sampleTotals);
        string[] closedHeaders;
        using (var wb = new XLWorkbook(flatClosedXmlPath))
        {
            IXLWorksheet ws = wb.Worksheets.First();
            closedHeaders = Enumerable.Range(1, 22).Select(c => ws.Cell(1, c).GetString()).ToArray();
            IXLCell dateCell = ws.Cell(2, 2);
            Assert.Equal(XLDataType.DateTime, dateCell.DataType);
            Assert.Equal("yyyy-mm-dd", dateCell.Style.NumberFormat.Format);
            Assert.Equal(new DateTime(2026, 3, 15), dateCell.GetDateTime());
            Assert.True(ws.Cell(3, 2).IsEmpty()); // 合计行日期列留空
        }

        string flatMiniExcelPath = Path.Combine(_tempDir, "std_flat_miniexcel.xlsx");
        await AccountingFlatExcelExporter.ExportStreamingMiniExcelAsync(flatMiniExcelPath, sampleDetails, sampleTotals, CancellationToken.None);
        using (var wb = new XLWorkbook(flatMiniExcelPath))
        {
            IXLWorksheet ws = wb.Worksheets.First();
            string[] miniHeaders = Enumerable.Range(1, 22).Select(c => ws.Cell(1, c).GetString()).ToArray();
            Assert.Equal(closedHeaders, miniHeaders); // 双通道 22 列表头顺序必须完全一致
            Assert.Equal("含税单价(2位)", closedHeaders[16]);
            Assert.Equal("金额(非税/2位)", closedHeaders[17]); // 统一「金额 / 税率 / 税额 / 价税合计」列序
            Assert.Equal("税率", closedHeaders[18]);
            Assert.Equal("税额(2位)", closedHeaders[19]);
            Assert.Equal("价税合计(2位)", closedHeaders[20]);
            Assert.Equal("PK-2026-03-00001", ws.Cell(2, 1).GetString());
            IXLCell dateCell = ws.Cell(2, 2);
            Assert.Equal(XLDataType.DateTime, dateCell.DataType);
            Assert.Equal("yyyy-mm-dd", dateCell.Style.NumberFormat.Format);
            Assert.Equal(new DateTime(2026, 3, 15), dateCell.GetDateTime());
            Assert.Equal("合计", ws.Cell(3, 1).GetString());
            Assert.True(ws.Cell(3, 2).IsEmpty()); // 合计行日期列留空
        }

        // 5. 物料异常与区间冲突清单导出：日期列均为 Excel 日期类型 + yyyy-mm-dd
        var auxService = new AuxiliaryExcelService();
        var dummyRow = new ParsedMaterialPriceRow(
            2, "1", new DateOnly(2026, 1, 5), "测试厂", "测试件", "SP-01", "SP-01",
            PricingMode.WeightCappedKg, 1.0m, null, 0.13m,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 6, 30),
            null, "同意", "2026-01-06", null, false, null, null);
        var dummyConflict = new DateRangeConflict(
            "G", "测试厂", "SP-01", "库内规则#1", "文件第2行",
            new DateOnly(2026, 4, 1), new DateOnly(2026, 6, 30), "重叠");
        var dummyPreview = new MaterialImportPreview(
            "m.xlsx", "m.xlsx", "sha", false, null, null,
            [dummyRow], [], new DateRangeCheckReport([dummyConflict], []), []);

        string matIssuesPath = Path.Combine(_tempDir, "std_mat_issues.xlsx");
        await auxService.ExportMaterialIssuesAsync(matIssuesPath, dummyPreview);
        using (var wb = new XLWorkbook(matIssuesPath))
        {
            IXLWorksheet ws1 = wb.Worksheet("物料行校验问题");
            Assert.Equal(XLDataType.DateTime, ws1.Cell(2, 8).DataType);
            Assert.Equal("yyyy-mm-dd", ws1.Cell(2, 8).Style.NumberFormat.Format);
            Assert.Equal(new DateTime(2026, 1, 1), ws1.Cell(2, 8).GetDateTime());
            Assert.Equal(XLDataType.DateTime, ws1.Cell(2, 9).DataType);
            Assert.Equal("yyyy-mm-dd", ws1.Cell(2, 9).Style.NumberFormat.Format);
            Assert.Equal(new DateTime(2026, 6, 30), ws1.Cell(2, 9).GetDateTime());

            IXLWorksheet ws2 = wb.Worksheet("区间重叠冲突");
            Assert.Equal(XLDataType.DateTime, ws2.Cell(2, 5).DataType);
            Assert.Equal("yyyy-mm-dd", ws2.Cell(2, 5).Style.NumberFormat.Format);
            Assert.Equal(new DateTime(2026, 4, 1), ws2.Cell(2, 5).GetDateTime());
            Assert.Equal(XLDataType.DateTime, ws2.Cell(2, 6).DataType);
            Assert.Equal("yyyy-mm-dd", ws2.Cell(2, 6).Style.NumberFormat.Format);
            Assert.Equal(new DateTime(2026, 6, 30), ws2.Cell(2, 6).GetDateTime());
        }

        // 6. 导入向后兼容：斜杠、简写、点分、中文日期、紧凑 8 位数字及 Excel 原生日期均在 ClosedXML 与 MiniExcel 双通道归一化为 YYYY-MM-DD
        string legacyMatPath = Path.Combine(_tempDir, "legacy_dates_mat.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            string[] h = ["下发日期", "供应商", "货品名称", "规格型号", "图纸重量/kg", "批准价格元/kg", "起始日期", "终止日期", "同意时间", "税率"];
            for (int c = 0; c < h.Length; c++) ws.Cell(1, c + 1).Value = h[c];

            // 行 2：斜杠 + 美式 M/d/yyyy + 紧凑数字 20260106
            ws.Cell(2, 1).Value = "6/30/2026";
            ws.Cell(2, 2).Value = "测试厂"; ws.Cell(2, 3).Value = "件1"; ws.Cell(2, 4).Value = "LEG-1";
            ws.Cell(2, 5).Value = 1m; ws.Cell(2, 6).Value = 10m;
            ws.Cell(2, 7).Value = "2026/1/1"; ws.Cell(2, 8).Value = "2026.06.30"; ws.Cell(2, 9).Value = 20260106; ws.Cell(2, 10).Value = "13%";

            // 行 3：中文日期 + 简写连字符 + 非日期文本同意说明保留原文
            ws.Cell(3, 1).Value = "2026年7月1日";
            ws.Cell(3, 2).Value = "测试厂"; ws.Cell(3, 3).Value = "件2"; ws.Cell(3, 4).Value = "LEG-2";
            ws.Cell(3, 5).Value = 1m; ws.Cell(3, 6).Value = 10m;
            ws.Cell(3, 7).Value = "2026-7-1"; ws.Cell(3, 8).Value = "2026年12月31日"; ws.Cell(3, 9).Value = "电话确认"; ws.Cell(3, 10).Value = "13%";

            // 行 4：斜杠带时间 -> 同意时间归一化为 YYYY-MM-DD
            ws.Cell(4, 1).Value = new DateTime(2026, 2, 3);
            ws.Cell(4, 2).Value = "测试厂"; ws.Cell(4, 3).Value = "件3"; ws.Cell(4, 4).Value = "LEG-3";
            ws.Cell(4, 5).Value = 1m; ws.Cell(4, 6).Value = 10m;
            ws.Cell(4, 7).Value = "2026/02/01"; ws.Cell(4, 8).Value = "2026/02/28"; ws.Cell(4, 9).Value = "2026/02/04 10:30:00"; ws.Cell(4, 10).Value = "13%";

            wb.SaveAs(legacyMatPath);
        }

        ParsedMaterialWorkbook legacyClosed = await _materialParser.ParseAsync(legacyMatPath);
        ParsedMaterialWorkbook legacyMini = MaterialMasterParser.ParseStreamingMiniExcel(legacyMatPath, CancellationToken.None);
        Assert.Equal(3, legacyClosed.Rows.Count);
        Assert.Equal(3, legacyMini.Rows.Count);

        Assert.Equal(new DateOnly(2026, 6, 30), legacyClosed.Rows[0].IssueDate);
        Assert.Equal(new DateOnly(2026, 1, 1), legacyClosed.Rows[0].EffectiveFrom);
        Assert.Equal(new DateOnly(2026, 6, 30), legacyClosed.Rows[0].EffectiveTo);
        Assert.Equal("2026-01-06", legacyClosed.Rows[0].AgreedAt);

        Assert.Equal(new DateOnly(2026, 7, 1), legacyClosed.Rows[1].IssueDate);
        Assert.Equal(new DateOnly(2026, 7, 1), legacyClosed.Rows[1].EffectiveFrom);
        Assert.Equal(new DateOnly(2026, 12, 31), legacyClosed.Rows[1].EffectiveTo);
        Assert.Equal("电话确认", legacyClosed.Rows[1].AgreedAt);

        Assert.Equal(new DateOnly(2026, 2, 3), legacyClosed.Rows[2].IssueDate);
        Assert.Equal(new DateOnly(2026, 2, 1), legacyClosed.Rows[2].EffectiveFrom);
        Assert.Equal(new DateOnly(2026, 2, 28), legacyClosed.Rows[2].EffectiveTo);
        Assert.Equal("2026-02-04", legacyClosed.Rows[2].AgreedAt);

        for (int i = 0; i < 3; i++)
        {
            Assert.Null(legacyClosed.Rows[i].ValidationError);
            Assert.Null(legacyMini.Rows[i].ValidationError);
            Assert.Equal(legacyClosed.Rows[i].IssueDate, legacyMini.Rows[i].IssueDate);
            Assert.Equal(legacyClosed.Rows[i].EffectiveFrom, legacyMini.Rows[i].EffectiveFrom);
            Assert.Equal(legacyClosed.Rows[i].EffectiveTo, legacyMini.Rows[i].EffectiveTo);
            Assert.Equal(legacyClosed.Rows[i].AgreedAt, legacyMini.Rows[i].AgreedAt);
        }

        // 7. 第三方采购开单解析器兼容 Excel 原生日期、斜杠简写与中文日期
        string legacyPurPath = Path.Combine(_tempDir, "legacy_dates_pur.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            ws.Cell(1, 6).Value = "采购开单";
            ws.Cell(2, 8).Value = "日期"; ws.Cell(2, 9).Value = "2026/1/5";
            ws.Cell(2, 10).Value = "单号"; ws.Cell(2, 11).Value = "PK-2026-01-00011";
            ws.Cell(4, 3).Value = "供应商"; ws.Cell(4, 4).Value = "测试厂";
            string[] h = ["仓库名称", "货品名称", "规格", "单位", "数量", "引用单号"];
            for (int c = 0; c < h.Length; c++) ws.Cell(6, c + 1).Value = h[c];
            ws.Cell(7, 1).Value = "库"; ws.Cell(7, 2).Value = "件A"; ws.Cell(7, 3).Value = "S1"; ws.Cell(7, 4).Value = "件"; ws.Cell(7, 5).Value = 10m; ws.Cell(7, 6).Value = "PV-2026-01-00001";
            ws.Cell(8, 1).Value = "合计"; ws.Cell(8, 5).Value = 10m;

            ws.Cell(11, 6).Value = "采购开单";
            ws.Cell(12, 8).Value = "日期"; ws.Cell(12, 9).Value = "2026年1月6日";
            ws.Cell(12, 10).Value = "单号"; ws.Cell(12, 11).Value = "PK-2026-01-00012";
            ws.Cell(14, 3).Value = "供应商"; ws.Cell(14, 4).Value = "测试厂";
            for (int c = 0; c < h.Length; c++) ws.Cell(16, c + 1).Value = h[c];
            ws.Cell(17, 1).Value = "库"; ws.Cell(17, 2).Value = "件B"; ws.Cell(17, 3).Value = "S2"; ws.Cell(17, 4).Value = "件"; ws.Cell(17, 5).Value = 5m; ws.Cell(17, 6).Value = "PV-2026-01-00002";
            ws.Cell(18, 1).Value = "合计"; ws.Cell(18, 5).Value = 5m;
            wb.SaveAs(legacyPurPath);
        }

        ParsedPurchaseWorkbook legacyPurParsed = await _purchaseParser.ParseAsync(legacyPurPath);
        Assert.Equal(2, legacyPurParsed.Vouchers.Count);
        Assert.Equal(new DateOnly(2026, 1, 5), legacyPurParsed.Vouchers[0].DocDate);
        Assert.Equal(new DateOnly(2026, 1, 6), legacyPurParsed.Vouchers[1].DocDate);
    }

    [Fact]
    public async Task ExcelNumericColumns_ApplyPerMetricPastelFillsAndFontColors_WithoutBreakingRoundTrip()
    {
        // 1. 标准采购开单导出：验证 15 列（含税率）数量/含税单价/金额/税率/税额/价税合计/送货重量/图纸重量/公斤价/偏差重量各自独立浅色底纹与字色
        string formatAPath = Path.Combine(_tempDir, "colored_format_a.xlsx");
        await _formatACodec.ExportAsync(formatAPath,
        [
            new FormatAVoucherBlock(
                "PK-2026-01-00099", new DateOnly(2026, 1, 10), "估价冲回", "测试厂", "INV-99", 100.00m,
                [new FormatAItemRow(1, "公司仓库", "抱箍焊合", "SP-99", "件", 10m, 10m, 88.50m, 0.13m, 11.50m, 100.00m, "PV-2026-01-00009", 1.2m, 1.5m, 10.0m, -0.3m)])
        ]);

        using (var wb = new XLWorkbook(formatAPath))
        {
            IXLWorksheet ws = wb.Worksheets.First();
            // 表头第 4 行 & 数据第 5 行 & 合计第 6 行（按「含税单价 / 金额 / 税率 / 税额 / 价税合计」排列）
            Assert.Equal("金额", ws.Cell(4, 7).GetString());
            Assert.Equal("税率", ws.Cell(4, 8).GetString());
            Assert.Equal("税额", ws.Cell(4, 9).GetString());
            Assert.Equal("价税合计", ws.Cell(4, 10).GetString());

            Assert.Equal(XLColor.FromHtml("#E0F2FE"), ws.Cell(4, 5).Style.Fill.BackgroundColor);  // 数量表头
            Assert.Equal(XLColor.FromHtml("#F0F9FF"), ws.Cell(5, 5).Style.Fill.BackgroundColor);  // 数量数据
            Assert.Equal(XLColor.FromHtml("#0369A1"), ws.Cell(5, 5).Style.Font.FontColor);

            Assert.Equal(XLColor.FromHtml("#FFF3E6"), ws.Cell(5, 6).Style.Fill.BackgroundColor);  // 含税单价
            Assert.Equal(XLColor.FromHtml("#C2410C"), ws.Cell(5, 6).Style.Font.FontColor);

            Assert.Equal(XLColor.FromHtml("#F5F3FF"), ws.Cell(5, 7).Style.Fill.BackgroundColor);  // 金额(非税)
            Assert.Equal(XLColor.FromHtml("#6D28D9"), ws.Cell(5, 7).Style.Font.FontColor);

            Assert.Equal(XLColor.FromHtml("#F8FAFC"), ws.Cell(5, 8).Style.Fill.BackgroundColor);  // 税率

            Assert.Equal(XLColor.FromHtml("#ECFEFF"), ws.Cell(5, 9).Style.Fill.BackgroundColor);  // 税额
            Assert.Equal(XLColor.FromHtml("#0E7490"), ws.Cell(5, 9).Style.Font.FontColor);

            Assert.Equal(XLColor.FromHtml("#EFF6FF"), ws.Cell(5, 10).Style.Fill.BackgroundColor); // 价税合计
            Assert.Equal(XLColor.FromHtml("#1D4ED8"), ws.Cell(5, 10).Style.Font.FontColor);
            Assert.True(ws.Cell(5, 10).Style.Font.Bold);

            Assert.Equal(XLColor.FromHtml("#ECFDF5"), ws.Cell(5, 12).Style.Fill.BackgroundColor); // 送货重量
            Assert.Equal(XLColor.FromHtml("#ECFDF5"), ws.Cell(5, 13).Style.Fill.BackgroundColor); // 图纸重量
            Assert.Equal(XLColor.FromHtml("#FEFCE8"), ws.Cell(5, 14).Style.Fill.BackgroundColor); // 公斤价
            Assert.Equal(XLColor.FromHtml("#F0FDFA"), ws.Cell(5, 15).Style.Fill.BackgroundColor); // 送货-图纸偏差

            Assert.Equal(XLColor.FromHtml("#DBEAFE"), ws.Cell(6, 10).Style.Fill.BackgroundColor); // 合计行价税合计
        }

        // 回读依然零预警无损
        ParsedFormatAWorkbook parsedA = await _formatACodec.ParseAsync(formatAPath);
        Assert.Empty(parsedA.Warnings);
        Assert.Equal(100.00m, Assert.Single(parsedA.Vouchers).DeclaredGrossTotal);
        Assert.Equal(0.13m, parsedA.Vouchers[0].Items[0].TaxRate);

        // 2. 财务核算平铺汇总表（ClosedXML 通道）：10 个数值列配色正确且按「金额 / 税率 / 税额 / 价税合计」统一顺序
        var flatExporter = new AccountingFlatExcelExporter();
        string flatPath = Path.Combine(_tempDir, "colored_flat.xlsx");
        await flatExporter.ExportAsync(
            flatPath,
            [
                new PurchaseDetailView(1, 1, "PK-2026-01-00099", new DateOnly(2026, 1, 10), "估价冲回", "测试厂", null,
                    "公司仓库", "抱箍焊合", "SP-99", "件", 10m, 1.2m, "PV-2026-01-00009", "2026-01",
                    CalcStatus.Calculated, ReconcileStatus.Unreconciled, false, 1.5m, -0.3m, false, 10m, "10", 0.13m,
                    88.50m, 11.50m, 100.00m)
            ],
            new PurchaseTotalsSummary(1, 10m, 88.50m, 11.50m, 100.00m));

        using (var wb = new XLWorkbook(flatPath))
        {
            IXLWorksheet ws = wb.Worksheets.First();
            Assert.Equal(XLColor.FromHtml("#F0F9FF"), ws.Cell(2, 9).Style.Fill.BackgroundColor);  // 数量
            Assert.Equal(XLColor.FromHtml("#ECFDF5"), ws.Cell(2, 12).Style.Fill.BackgroundColor); // 送货重量
            Assert.Equal(XLColor.FromHtml("#ECFDF5"), ws.Cell(2, 13).Style.Fill.BackgroundColor); // 图纸重量
            Assert.Equal(XLColor.FromHtml("#F0FDFA"), ws.Cell(2, 14).Style.Fill.BackgroundColor); // 偏差
            Assert.Equal(XLColor.FromHtml("#FEFCE8"), ws.Cell(2, 16).Style.Fill.BackgroundColor); // 公斤/固定价
            Assert.Equal(XLColor.FromHtml("#FFF3E6"), ws.Cell(2, 17).Style.Fill.BackgroundColor); // 含税单价
            Assert.Equal(XLColor.FromHtml("#F5F3FF"), ws.Cell(2, 18).Style.Fill.BackgroundColor); // 非税金额
            Assert.Equal(XLColor.FromHtml("#F8FAFC"), ws.Cell(2, 19).Style.Fill.BackgroundColor); // 税率
            Assert.Equal(XLColor.FromHtml("#ECFEFF"), ws.Cell(2, 20).Style.Fill.BackgroundColor); // 税额
            Assert.Equal(XLColor.FromHtml("#EFF6FF"), ws.Cell(2, 21).Style.Fill.BackgroundColor); // 价税合计
            Assert.True(ws.Cell(2, 21).Style.Font.Bold);
            Assert.Equal(88.50m, (decimal)ws.Cell(3, 18).GetDouble()); // 合计行非税金额在第 18 列
            Assert.True(ws.Cell(3, 19).IsEmpty()); // 合计行税率列留空
        }

        // 3. 物料与采购模板：数值列着色正确且可干净解析
        string matTpl = Path.Combine(_tempDir, "colored_mat_tpl.xlsx");
        string purTpl = Path.Combine(_tempDir, "colored_pur_tpl.xlsx");
        await _templateGenerator.GenerateMaterialTemplateAsync(matTpl);
        await _templateGenerator.GeneratePurchaseSampleTemplateAsync(purTpl);

        using (var wb = new XLWorkbook(matTpl))
        {
            IXLWorksheet ws = wb.Worksheets.First();
            Assert.Equal(XLColor.FromHtml("#ECFDF5"), ws.Cell(2, 6).Style.Fill.BackgroundColor);  // 图纸重量
            Assert.Equal(XLColor.FromHtml("#FEFCE8"), ws.Cell(2, 7).Style.Fill.BackgroundColor);  // 批准价格
            Assert.Equal(XLColor.FromHtml("#F8FAFC"), ws.Cell(2, 14).Style.Fill.BackgroundColor); // 税率
        }

        using (var wb = new XLWorkbook(purTpl))
        {
            IXLWorksheet ws = wb.Worksheets.First();
            // 标准采购开单模板：第 5 行首条明细与第 7 行合计行着色符合 15 列指标色板
            Assert.Equal(XLColor.FromHtml("#F0F9FF"), ws.Cell(5, 5).Style.Fill.BackgroundColor);  // 数量
            Assert.Equal(XLColor.FromHtml("#FFF3E6"), ws.Cell(5, 6).Style.Fill.BackgroundColor);  // 含税单价
            Assert.Equal(XLColor.FromHtml("#F5F3FF"), ws.Cell(5, 7).Style.Fill.BackgroundColor);  // 金额(非税)
            Assert.Equal(XLColor.FromHtml("#F8FAFC"), ws.Cell(5, 8).Style.Fill.BackgroundColor);  // 税率
            Assert.Equal(XLColor.FromHtml("#ECFEFF"), ws.Cell(5, 9).Style.Fill.BackgroundColor);  // 税额
            Assert.Equal(XLColor.FromHtml("#EFF6FF"), ws.Cell(5, 10).Style.Fill.BackgroundColor); // 价税合计
            Assert.Equal(XLColor.FromHtml("#ECFDF5"), ws.Cell(5, 12).Style.Fill.BackgroundColor); // 送货重量
            Assert.Equal(XLColor.FromHtml("#ECFDF5"), ws.Cell(5, 13).Style.Fill.BackgroundColor); // 图纸重量
            Assert.Equal(XLColor.FromHtml("#FEFCE8"), ws.Cell(5, 14).Style.Fill.BackgroundColor); // 公斤价
            Assert.Equal(XLColor.FromHtml("#F0FDFA"), ws.Cell(5, 15).Style.Fill.BackgroundColor); // 偏差重量
            Assert.Equal(XLColor.FromHtml("#DBEAFE"), ws.Cell(7, 10).Style.Fill.BackgroundColor); // 合计行价税合计
        }
    }

    [Fact]
    public async Task ExportedTemplates_AndStandardVoucher_SetAdequateColumnWidthsForStoredStrings()
    {
        // 1. 物料价格表模板：验证 15 列宽度充分适配中英文表头、日期、长文本及留空备注列
        string matTpl = Path.Combine(_tempDir, "width_mat_tpl.xlsx");
        await _templateGenerator.GenerateMaterialTemplateAsync(matTpl);
        using (var wb = new XLWorkbook(matTpl))
        {
            IXLWorksheet ws = wb.Worksheets.First();
            Assert.True(ws.Column(2).Width >= 14, "下发日期列宽应容纳 YYYY-MM-DD");
            Assert.True(ws.Column(3).Width >= 28, "供应商列宽应容纳工商全称");
            Assert.True(ws.Column(4).Width >= 22, "货品名称列宽应容纳典型物料名");
            Assert.True(ws.Column(5).Width >= 24, "规格型号列宽应容纳长图号");
            Assert.True(ws.Column(6).Width >= 16, "图纸重量/kg 表头不应截断");
            Assert.True(ws.Column(7).Width >= 18, "批准价格元/kg 表头不应截断");
            Assert.True(ws.Column(8).Width >= 14, "起始日期列宽应容纳 YYYY-MM-DD");
            Assert.True(ws.Column(9).Width >= 14, "终止日期列宽应容纳 YYYY-MM-DD");
            Assert.True(ws.Column(10).Width >= 24, "价格备注列宽应留足空间");
            Assert.True(ws.Column(11).Width >= 22, "「供应商  是否同意」表头不应截断");
            Assert.True(ws.Column(12).Width >= 14, "同意时间列宽应容纳 YYYY-MM-DD");
            Assert.True(ws.Column(13).Width >= 20, "留空的确认备注列不应被缩窄");
            Assert.True(ws.Column(15).Width >= 14, "计价方式列宽应容纳中文表头与选项");
        }

        // 2. 标准采购开单模板：验证 15 列基础最小列宽适配各字段典型长度
        string purTpl = Path.Combine(_tempDir, "width_pur_tpl.xlsx");
        await _templateGenerator.GeneratePurchaseSampleTemplateAsync(purTpl);
        using (var wb = new XLWorkbook(purTpl))
        {
            IXLWorksheet ws = wb.Worksheets.First();
            Assert.True(ws.Column(1).Width >= 14);  // 仓库名称 / 单据类型
            Assert.True(ws.Column(2).Width >= 22);  // 货品名称
            Assert.True(ws.Column(3).Width >= 24);  // 规格
            Assert.True(ws.Column(6).Width >= 15);  // 含税单价
            Assert.True(ws.Column(7).Width >= 17);  // 金额
            Assert.True(ws.Column(8).Width >= 10);  // 税率
            Assert.True(ws.Column(9).Width >= 15);  // 税额
            Assert.True(ws.Column(10).Width >= 18); // 价税合计
            Assert.True(ws.Column(11).Width >= 21); // 引用单号
            Assert.True(ws.Column(12).Width >= 13); // 送货重量
            Assert.True(ws.Column(15).Width >= 14); // 送货重量-图纸重量
        }

        // 3. 长字符串场景：标准采购开单导出应按实际字符宽度自动扩展列宽（受上限约束）且保持无损回读
        string longPath = Path.Combine(_tempDir, "width_long_voucher.xlsx");
        await _formatACodec.ExportAsync(longPath,
        [
            new FormatAVoucherBlock(
                DocNo: "PK-2026-12-0000888",
                DocDate: new DateOnly(2026, 12, 22),
                DocType: "估价冲回",
                SupplierName: "示例华东精密重型装备制造科技股份有限公司",
                InvoiceNo: "INV-20261222-0001/INV-20261222-0002",
                DeclaredGrossTotal: 12345678.90m,
                Items:
                [
                    new FormatAItemRow(
                        SourceRowNo: 1,
                        WarehouseName: "第一原料成品综合立体库",
                        MaterialName: "重型不锈钢防震支座加强总成焊合件",
                        Spec: "DEMO-SPEC-2026-REV03-LONG-00099",
                        Unit: "件",
                        Quantity: 10000m,
                        TaxInclusiveUnitPrice: 1234.57m,
                        NetAmount: 10925379.56m,
                        TaxRate: 0.13m,
                        TaxAmount: 1420299.34m,
                        GrossAmount: 12345678.90m,
                        RefDocNo: "PV-2026-12-000012345678",
                        DeliveryWeight: 123.46m,
                        DrawingWeight: 125.00m,
                        PricePerKg: 10.00m,
                        UnitWeightDeviation: -1.54m)
                ])
        ]);

        using (var wb = new XLWorkbook(longPath))
        {
            IXLWorksheet ws = wb.Worksheets.First();
            Assert.True(ws.Column(1).Width > 14, "长仓库名称应自动扩宽第 1 列");
            Assert.True(ws.Column(2).Width > 22, "长货品名称应自动扩宽第 2 列");
            Assert.True(ws.Column(3).Width > 24, "长规格编号应自动扩宽第 3 列");
            Assert.True(ws.Column(3).Width <= 40, "列宽不应超出上限");
            Assert.True(ws.Column(11).Width > 21, "长引用单号应自动扩宽第 11 列");
            Assert.True(ws.Column(6).Width + ws.Column(7).Width + ws.Column(8).Width + ws.Column(9).Width >= 57, "供应商合并区总宽应容纳长公司全称");
        }

        ParsedFormatAWorkbook reparsed = await _formatACodec.ParseAsync(longPath);
        Assert.Empty(reparsed.Warnings);
        Assert.Single(reparsed.Vouchers);
        Assert.Equal(0.13m, reparsed.Vouchers[0].Items[0].TaxRate);

        // 4. 校验缺少必填「税率」列的旧 14 列文件会被显式拦截提示
        string missingTaxPath = Path.Combine(_tempDir, "missing_tax_col.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("采购开单");
            ws.Cell(1, 1).Value = "采购开单";
            ws.Cell(2, 1).Value = "日期"; ws.Cell(2, 2).Value = "2026-12-22";
            ws.Cell(2, 5).Value = "单号"; ws.Cell(2, 6).Value = "PK-2026-12-00099";
            ws.Cell(3, 5).Value = "供应商"; ws.Cell(3, 6).Value = "示例厂";
            string[] legacyCols = ["仓库名称", "货品名称", "规格", "单位", "数量", "含税单价", "金额", "税额", "价税合计", "引用单号"];
            for (int c = 0; c < legacyCols.Length; c++) ws.Cell(4, c + 1).Value = legacyCols[c];
            ws.Cell(5, 1).Value = "示例仓库"; ws.Cell(5, 2).Value = "测试件"; ws.Cell(5, 3).Value = "S1"; ws.Cell(5, 4).Value = "件"; ws.Cell(5, 5).Value = 10m;
            wb.SaveAs(missingTaxPath);
        }

        ParsedFormatAWorkbook missingTaxParsed = await _formatACodec.ParseAsync(missingTaxPath);
        Assert.Empty(missingTaxParsed.Vouchers);
        Assert.Contains(missingTaxParsed.Warnings, w => w.Contains("缺少必填「税率」列"));
    }

    [Fact]
    public async Task AllExcelImporters_RoundValuesExceeding2Decimals_UsingAwayFromZero()
    {
        // 1. 第三方采购开单导入（数量、送货重量列、备注单重、合计数量超过 2 位均四舍五入）
        string purPath = Path.Combine(_tempDir, "round_purchase.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            ws.Cell(1, 5).Value = "采购开单";
            ws.Cell(2, 7).Value = "日期"; ws.Cell(2, 8).Value = "2026-12-20";
            ws.Cell(2, 9).Value = "单号"; ws.Cell(2, 10).Value = "PK-2026-12-00991";
            ws.Cell(4, 1).Value = "单据类型"; ws.Cell(4, 2).Value = "估价冲回";
            ws.Cell(4, 3).Value = "供应商"; ws.Cell(4, 4).Value = "示例机械有限公司";
            string[] h = ["仓库名称", "货品名称", "规格", "单位", "数量", "引用单号", "送货重量", "备注"];
            for (int c = 0; c < h.Length; c++) ws.Cell(6, c + 1).Value = h[c];
            ws.Cell(7, 1).Value = "库A"; ws.Cell(7, 2).Value = "件A"; ws.Cell(7, 3).Value = "R-01"; ws.Cell(7, 4).Value = "件"; ws.Cell(7, 5).Value = 10.125m; ws.Cell(7, 6).Value = "PV-2026-06-00001"; ws.Cell(7, 7).Value = 2.345m;
            ws.Cell(8, 1).Value = "库A"; ws.Cell(8, 2).Value = "件B"; ws.Cell(8, 3).Value = "R-02"; ws.Cell(8, 4).Value = "件"; ws.Cell(8, 5).Value = 5.124m; ws.Cell(8, 6).Value = "PV-2026-06-00002"; ws.Cell(8, 8).Value = "1.235Kg/件";
            ws.Cell(9, 1).Value = "合计"; ws.Cell(9, 5).Value = 15.249m;
            wb.SaveAs(purPath);
        }

        ParsedPurchaseWorkbook purParsed = await _purchaseParser.ParseAsync(purPath);
        ParsedPurchaseVoucherBlock purV = Assert.Single(purParsed.Vouchers);
        Assert.Equal(15.25m, purV.DeclaredTotalQuantity);
        Assert.Empty(purV.Warnings);
        Assert.Equal(10.13m, purV.Items[0].Quantity);
        Assert.Equal(2.35m, purV.Items[0].DeliveryWeight);
        Assert.Equal(5.12m, purV.Items[1].Quantity);
        Assert.Equal(1.24m, purV.Items[1].DeliveryWeight);

        // 2. 财务物料价格表导入（ClosedXML 与 MiniExcel 双通道：图纸重量与单价四舍五入，1.5% 税率完好保留）
        string matPath = Path.Combine(_tempDir, "round_material.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            string[] h = ["供应商", "货品名称", "规格型号", "图纸重量/kg", "批准价格元/kg", "起始日期", "终止日期", "税率"];
            for (int c = 0; c < h.Length; c++) ws.Cell(1, c + 1).Value = h[c];
            ws.Cell(2, 1).Value = "示例机械有限公司"; ws.Cell(2, 2).Value = "件A"; ws.Cell(2, 3).Value = "R-01"; ws.Cell(2, 4).Value = 2.505m; ws.Cell(2, 5).Value = 11.125m; ws.Cell(2, 6).Value = "2026-01-01"; ws.Cell(2, 7).Value = "2026-12-31"; ws.Cell(2, 8).Value = "1.5%";
            ws.Cell(3, 1).Value = "示例机械有限公司"; ws.Cell(3, 2).Value = "件B"; ws.Cell(3, 3).Value = "R-02"; ws.Cell(3, 4).Value = 1.234m; ws.Cell(3, 5).Value = 9.874m; ws.Cell(3, 6).Value = "2026-01-01"; ws.Cell(3, 7).Value = "2026-12-31"; ws.Cell(3, 8).Value = "13%";
            wb.SaveAs(matPath);
        }

        ParsedMaterialWorkbook matClosed = await _materialParser.ParseAsync(matPath);
        ParsedMaterialWorkbook matMini = MaterialMasterParser.ParseStreamingMiniExcel(matPath, CancellationToken.None);
        foreach (ParsedMaterialWorkbook mat in new[] { matClosed, matMini })
        {
            Assert.Equal(2, mat.Rows.Count);
            Assert.Equal(2.51m, mat.Rows[0].DrawingWeight);
            Assert.Equal(11.13m, mat.Rows[0].UnitPrice);
            Assert.Equal(0.015m, mat.Rows[0].TaxRate);
            Assert.Equal(1.23m, mat.Rows[1].DrawingWeight);
            Assert.Equal(9.87m, mat.Rows[1].UnitPrice);
            Assert.Equal(0.13m, mat.Rows[1].TaxRate);
        }

        // 3. 标准采购开单（供应商对账文件）导入：表头价税合计及明细全部金额/度量字段超过 2 位均四舍五入
        string supReconPath = Path.Combine(_tempDir, "round_format_a_supplier.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("采购开单");
            ws.Cell(1, 1).Value = "采购开单";
            ws.Cell(2, 1).Value = "日期"; ws.Cell(2, 2).Value = "2026-12-20";
            ws.Cell(2, 5).Value = "单号"; ws.Cell(2, 6).Value = "PK-2026-12-00991";
            ws.Cell(3, 5).Value = "供应商"; ws.Cell(3, 6).Value = "示例机械有限公司";
            ws.Cell(3, 10).Value = "价税合计"; ws.Cell(3, 11).Value = 100.005m;
            string[] cols = ["仓库名称", "货品名称", "规格", "单位", "数量", "含税单价", "金额", "税率", "税额", "价税合计", "引用单号", "送货重量", "图纸重量", "公斤价", "送货重量-图纸重量"];
            for (int c = 0; c < cols.Length; c++) ws.Cell(4, c + 1).Value = cols[c];
            ws.Cell(5, 1).Value = "库A"; ws.Cell(5, 2).Value = "件A"; ws.Cell(5, 3).Value = "R-01"; ws.Cell(5, 4).Value = "件";
            ws.Cell(5, 5).Value = 10.125m;
            ws.Cell(5, 6).Value = 26.375m;
            ws.Cell(5, 7).Value = 88.4956m;
            ws.Cell(5, 8).Value = "1.5%";
            ws.Cell(5, 9).Value = 11.5044m;
            ws.Cell(5, 10).Value = 100.005m;
            ws.Cell(5, 11).Value = "PV-2026-06-00001";
            ws.Cell(5, 12).Value = 2.345m;
            ws.Cell(5, 13).Value = 2.505m;
            ws.Cell(5, 14).Value = 10.555m;
            ws.Cell(5, 15).Value = -0.155m;
            wb.SaveAs(supReconPath);
        }

        ParsedFormatAWorkbook fmtParsed = await _formatACodec.ParseAsync(supReconPath);
        Assert.Empty(fmtParsed.Warnings);
        FormatAVoucherBlock fmtV = Assert.Single(fmtParsed.Vouchers);
        Assert.Equal(100.01m, fmtV.DeclaredGrossTotal);
        FormatAItemRow fmtRow = Assert.Single(fmtV.Items);
        Assert.Equal(10.13m, fmtRow.Quantity);
        Assert.Equal(26.38m, fmtRow.TaxInclusiveUnitPrice);
        Assert.Equal(88.50m, fmtRow.NetAmount);
        Assert.Equal(0.015m, fmtRow.TaxRate);
        Assert.Equal(11.50m, fmtRow.TaxAmount);
        Assert.Equal(100.01m, fmtRow.GrossAmount);
        Assert.Equal(2.35m, fmtRow.DeliveryWeight);
        Assert.Equal(2.51m, fmtRow.DrawingWeight);
        Assert.Equal(10.56m, fmtRow.PricePerKg);
        Assert.Equal(-0.16m, fmtRow.UnitWeightDeviation);

        // 4. 批量补录送货重量表导入：超过 2 位同样四舍五入
        string patchPath = Path.Combine(_tempDir, "round_weight_patch.xlsx");
        using (var wb = new XLWorkbook())
        {
            IXLWorksheet ws = wb.Worksheets.Add("送货重量补录");
            ws.Cell(1, 1).Value = "单号"; ws.Cell(1, 2).Value = "引用单号"; ws.Cell(1, 3).Value = "货品名称"; ws.Cell(1, 4).Value = "规格"; ws.Cell(1, 5).Value = "送货重量";
            ws.Cell(2, 1).Value = "PK-2026-12-00991"; ws.Cell(2, 2).Value = "PV-2026-06-00001"; ws.Cell(2, 3).Value = "件A"; ws.Cell(2, 4).Value = "R-01"; ws.Cell(2, 5).Value = 2.345m;
            ws.Cell(3, 1).Value = "PK-2026-12-00991"; ws.Cell(3, 2).Value = "PV-2026-06-00002"; ws.Cell(3, 3).Value = "件B"; ws.Cell(3, 4).Value = "R-02"; ws.Cell(3, 5).Value = 1.234m;
            wb.SaveAs(patchPath);
        }

        (IReadOnlyList<ParsedWeightPatchRow> patchRows, IReadOnlyList<string> patchWarnings) = await new AuxiliaryExcelService().ParseAsync(patchPath);
        Assert.Empty(patchWarnings);
        Assert.Equal(2, patchRows.Count);
        Assert.Equal(2.35m, patchRows[0].DeliveryWeight);
        Assert.Equal(1.23m, patchRows[1].DeliveryWeight);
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
        ws.Cell(4, 4).Value = "示例甲橡塑科技有限公司";
        ws.Cell(5, 1).Value = "结算单位";
        ws.Cell(5, 2).Value = "示例甲橡塑科技有限公司";

        string[] h1 = ["仓库名称", "货品名称", "规格", "单位", "数量", "单价", "税率", "税款", "货款", "引用单号", "备注", "附项"];
        for (int c = 0; c < h1.Length; c++) ws.Cell(6, c + 1).Value = h1[c];

        ws.Cell(7, 1).Value = "公司仓库"; ws.Cell(7, 2).Value = "胶板（WX)"; ws.Cell(7, 3).Value = "GV03203010019"; ws.Cell(7, 4).Value = "件"; ws.Cell(7, 5).Value = 271m; ws.Cell(7, 10).Value = "PV-2026-02-00500"; ws.Cell(7, 12).Value = ">>";
        ws.Cell(8, 1).Value = "公司仓库"; ws.Cell(8, 2).Value = "胶板（WX)"; ws.Cell(8, 3).Value = "GV03203010019"; ws.Cell(8, 4).Value = "件"; ws.Cell(8, 5).Value = 100m; ws.Cell(8, 10).Value = "PV-2026-05-00442"; ws.Cell(8, 12).Value = ">>";
        ws.Cell(9, 1).Value = "公司仓库"; ws.Cell(9, 2).Value = "硅胶圈（WX）"; ws.Cell(9, 3).Value = ""; ws.Cell(9, 4).Value = "件"; ws.Cell(9, 5).Value = 20m; ws.Cell(9, 10).Value = "PV-2026-02-00499"; ws.Cell(9, 12).Value = ">>";
        ws.Cell(10, 1).Value = "公司仓库"; ws.Cell(10, 2).Value = "硅胶条"; ws.Cell(10, 3).Value = "宽11"; ws.Cell(10, 4).Value = "米"; ws.Cell(10, 5).Value = 30.8m; ws.Cell(10, 10).Value = "PV-2026-08-00625"; ws.Cell(10, 12).Value = ">>";
        ws.Cell(11, 1).Value = "合计"; ws.Cell(11, 5).Value = 421.8m;
        ws.Cell(13, 1).Value = "制单人"; ws.Cell(13, 2).Value = "示例制单员";
        ws.Cell(14, 1).Value = "审核人"; ws.Cell(14, 2).Value = "示例审核员";

        // 单据 2（同 Sheet 纵向拼接，包含「送货重量」列）
        ws.Cell(17, 6).Value = "采购开单";
        ws.Cell(18, 8).Value = "日期"; ws.Cell(18, 9).Value = "2026-12-19";
        ws.Cell(18, 10).Value = "单号"; ws.Cell(18, 11).Value = "PK-2026-12-00033";
        ws.Cell(19, 1).Value = "单据类型"; ws.Cell(19, 2).Value = "估价冲回";
        ws.Cell(19, 3).Value = "供应商"; ws.Cell(19, 4).Value = "示例乙机械有限公司";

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
        ws.Cell(3, 3).Value = "供应商"; ws.Cell(3, 4).Value = "示例乙机械有限公司";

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
        ws.Cell(2, 1).Value = "176"; ws.Cell(2, 2).Value = "6/30/2026"; ws.Cell(2, 3).Value = "示例乙机械"; ws.Cell(2, 4).Value = "电机支座焊合"; ws.Cell(2, 5).Value = "RMV1306030006作废"; ws.Cell(2, 6).Value = 4.22m; ws.Cell(2, 7).Value = 10.5m; ws.Cell(2, 8).Value = "2026/01/01"; ws.Cell(2, 9).Value = "2026/12/31"; ws.Cell(2, 14).Value = "13%";
        // 行 3：有效行（同序号 176）
        ws.Cell(3, 1).Value = "176"; ws.Cell(3, 2).Value = "6/30/2026"; ws.Cell(3, 3).Value = "示例乙机械"; ws.Cell(3, 4).Value = "电机支座焊合"; ws.Cell(3, 5).Value = "RMV1306030006"; ws.Cell(3, 6).Value = 4.22m; ws.Cell(3, 7).Value = 10.5m; ws.Cell(3, 8).Value = "2026/01/01"; ws.Cell(3, 9).Value = "2026/12/31"; ws.Cell(3, 14).Value = "13%";
        // 行 4：版本 1
        ws.Cell(4, 1).Value = "307"; ws.Cell(4, 2).Value = "10/9/2026"; ws.Cell(4, 3).Value = "示例乙机械"; ws.Cell(4, 4).Value = "籽粒升运头焊合"; ws.Cell(4, 5).Value = "GMV1401220051"; ws.Cell(4, 6).Value = 14.71m; ws.Cell(4, 7).Value = 9.8m; ws.Cell(4, 8).Value = "2025/01/01"; ws.Cell(4, 9).Value = "2026/01/31"; ws.Cell(4, 14).Value = "13%";
        // 行 5：修订版 a（待批价格为空）
        ws.Cell(5, 1).Value = "308"; ws.Cell(5, 2).Value = "10/9/2026"; ws.Cell(5, 3).Value = "示例乙机械"; ws.Cell(5, 4).Value = "籽粒升运头焊合"; ws.Cell(5, 5).Value = "GMV1401220051a"; ws.Cell(5, 6).Value = 14.74m; ws.Cell(5, 7).Value = ""; ws.Cell(5, 8).Value = "2025/01/01"; ws.Cell(5, 9).Value = "2026/01/31"; ws.Cell(5, 14).Value = 0.13m;
        // 行 6：带“/一次性结算”与双备注列
        ws.Cell(6, 1).Value = "309"; ws.Cell(6, 2).Value = "10/9/2026"; ws.Cell(6, 3).Value = "示例乙机械"; ws.Cell(6, 4).Value = "筒座"; ws.Cell(6, 5).Value = "GMV1401220061/一次性结算"; ws.Cell(6, 6).Value = 5.39m; ws.Cell(6, 7).Value = 11.2m; ws.Cell(6, 8).Value = "2025/01/01"; ws.Cell(6, 9).Value = "2026/01/31"; ws.Cell(6, 10).Value = "价格备注J"; ws.Cell(6, 11).Value = "同意"; ws.Cell(6, 12).Value = "2026/10/10"; ws.Cell(6, 13).Value = "确认备注M"; ws.Cell(6, 14).Value = "13%";

        wb.SaveAs(path);
    }

    private static void CreateOverlappingMaterialWorkbook(string path)
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("Sheet1");

        string[] headers = ["供应商", "货品名称", "规格型号", "图纸重量/kg", "批准价格元/kg", "起始日期", "终止日期", "税率"];
        for (int c = 0; c < headers.Length; c++) ws.Cell(1, c + 1).Value = headers[c];

        // 与库中 RMV1306030006 (2026/01/01~2026/12/31) 重叠！
        ws.Cell(2, 1).Value = "示例乙机械";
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
