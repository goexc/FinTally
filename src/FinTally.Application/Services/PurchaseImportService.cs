using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Engines;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Application.Services;

public sealed class PurchaseImportService
{
    private readonly IThirdPartyPurchaseParser _parser;
    private readonly ISupplierRepository _supplierRepository;
    private readonly IImportBatchRepository _batchRepository;
    private readonly IPurchaseRepository _purchaseRepository;
    private readonly IBackupService _backupService;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IAuditLogRepository _auditLogRepository;
    private readonly IUnitOfWork _unitOfWork;

    public PurchaseImportService(
        IThirdPartyPurchaseParser parser,
        ISupplierRepository supplierRepository,
        IImportBatchRepository batchRepository,
        IPurchaseRepository purchaseRepository,
        IBackupService backupService,
        ISettingsRepository settingsRepository,
        IAuditLogRepository auditLogRepository,
        IUnitOfWork unitOfWork)
    {
        _parser = parser;
        _supplierRepository = supplierRepository;
        _batchRepository = batchRepository;
        _purchaseRepository = purchaseRepository;
        _backupService = backupService;
        _settingsRepository = settingsRepository;
        _auditLogRepository = auditLogRepository;
        _unitOfWork = unitOfWork;
    }

    public async Task<PurchaseImportPreview> PreviewImportAsync(string filePath, CancellationToken ct = default)
    {
        ParsedPurchaseWorkbook workbook = await _parser.ParseAsync(filePath, ct);

        // 第 1 层：文件级 SHA-256 哈希查重
        ImportBatch? activeDup = await _batchRepository.FindActiveBySha256Async(
            BatchType.Purchase, workbook.FileSha256, ct);
        if (activeDup is not null)
        {
            return new PurchaseImportPreview(
                workbook.FilePath,
                workbook.FileName,
                workbook.FileSha256,
                IsExactFileDuplicate: true,
                DuplicateBatchNo: activeDup.BatchNo,
                DuplicateImportedAt: activeDup.ImportedAt,
                VoucherCount: workbook.Vouchers.Count,
                Items: [],
                Warnings: [.. workbook.FileWarnings, $"【文件级防重拦截】完全相同的文件已于 {activeDup.ImportedAt} 在批次 {activeDup.BatchNo} 导入过。"]);
        }

        var warnings = new List<string>(workbook.FileWarnings);
        var candidates = new List<IncomingPurchaseCandidate>();
        var rawMetadata = new List<(
            ParsedPurchaseVoucherBlock Voucher,
            ParsedPurchaseItemRow Row,
            DateOnly DocDate,
            string SupplierResolvedName,
            string BusinessKey,
            string Fingerprint)>();

        // 预加载全部供应商及别名映射
        IReadOnlyList<SupplierWithAliases> suppliers = await _supplierRepository.GetAllWithAliasesAsync(ct);
        var supplierLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (SupplierWithAliases sup in suppliers)
        {
            supplierLookup[sup.CanonicalName] = sup.CanonicalName;
            foreach (string alias in sup.Aliases)
            {
                supplierLookup[alias] = sup.CanonicalName;
            }
        }

        foreach (ParsedPurchaseVoucherBlock voucher in workbook.Vouchers)
        {
            warnings.AddRange(voucher.Warnings);

            string normSupplierRaw = TextNormalizer.NormalizeSupplierName(voucher.SupplierRawName);
            string resolvedSupplierName = supplierLookup.TryGetValue(normSupplierRaw, out string? mapped)
                ? mapped
                : normSupplierRaw;

            string? headerError = null;
            if (string.IsNullOrWhiteSpace(voucher.DocNo))
            {
                headerError = $"第 {voucher.HeaderStartRow} 行所属单据缺少单号。";
            }
            else if (!voucher.DocDate.HasValue)
            {
                headerError = $"单据 {voucher.DocNo} 缺少有效日期。";
            }
            else if (string.IsNullOrEmpty(normSupplierRaw))
            {
                headerError = $"单据 {voucher.DocNo} 缺少供应商名称。";
            }

            DateOnly effectiveDocDate = voucher.DocDate ?? DateOnly.MinValue;
            var seenInVoucherSignatures = new Dictionary<string, (int Count, HashSet<string> DistinctProfiles)>(StringComparer.Ordinal);

            foreach (ParsedPurchaseItemRow row in voucher.Items)
            {
                string? validationError = headerError ?? row.ValidationError;
                string baseBizKey = string.IsNullOrWhiteSpace(voucher.DocNo) || string.IsNullOrWhiteSpace(row.MaterialName)
                    ? string.Empty
                    : TextNormalizer.BuildPurchaseBusinessKey(voucher.DocNo, row.RefDocNo, row.MaterialName, row.Spec);

                string bizKey = baseBizKey;
                if (!string.IsNullOrEmpty(baseBizKey) && string.IsNullOrEmpty(validationError))
                {
                    // P1-7：同单据内若同一 (PK+PV+品名+规格) 出现多行且仓库或送货重量不同（合法拆仓/分批），
                    // 自动追加仓库/序号消歧并提示预警；若仓库、数量、重量完全一致则仍按原键交由去重引擎拦死！
                    string lineProfile = $"{TextNormalizer.NormalizeKeySegment(row.WarehouseName)}|{FinanceMath.ToScaled6(row.Quantity).ToString(System.Globalization.CultureInfo.InvariantCulture)}|{FinanceMath.ToScaled6Nullable(row.DeliveryWeight)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL"}";
                    if (!seenInVoucherSignatures.TryGetValue(baseBizKey, out var tracker))
                    {
                        var set = new HashSet<string>(StringComparer.Ordinal) { lineProfile };
                        seenInVoucherSignatures[baseBizKey] = (1, set);
                    }
                    else
                    {
                        bool isDistinctSplit = tracker.DistinctProfiles.Add(lineProfile);
                        if (isDistinctSplit)
                        {
                            int nextSeq = tracker.Count + 1;
                            seenInVoucherSignatures[baseBizKey] = (nextSeq, tracker.DistinctProfiles);
                            string whSeg = TextNormalizer.NormalizeKeySegment(row.WarehouseName);
                            bizKey = $"{baseBizKey}|SPLIT#{nextSeq}{(string.IsNullOrEmpty(whSeg) ? string.Empty : ":" + whSeg)}";
                            warnings.Add($"单据 {voucher.DocNo} 第 {row.SourceRowNo} 行存在同图号不同仓库/批次拆分行，已自动消歧标识为 {bizKey}。");
                        }
                    }
                }

                string fingerprint = string.IsNullOrEmpty(validationError)
                    ? TextNormalizer.BuildPurchaseContentFingerprint(
                        effectiveDocDate.ToString("yyyy-MM-dd"),
                        resolvedSupplierName,
                        row.WarehouseName,
                        row.MaterialName,
                        row.Spec,
                        row.Unit,
                        FinanceMath.ToScaled6(row.Quantity),
                        FinanceMath.ToScaled6Nullable(row.DeliveryWeight),
                        row.RefDocNo,
                        row.Remark)
                    : string.Empty;

                candidates.Add(new IncomingPurchaseCandidate(
                    row.SourceRowNo,
                    voucher.DocNo,
                    row.RefDocNo,
                    row.MaterialName,
                    row.Spec,
                    bizKey,
                    fingerprint,
                    validationError));

                rawMetadata.Add((voucher, row, effectiveDocDate, resolvedSupplierName, bizKey, fingerprint));
            }
        }

        // 第 2 层：批量查询库中已存在的 business_key 快照并分桶
        var keysToCheck = candidates
            .Where(c => string.IsNullOrWhiteSpace(c.ValidationError) && !string.IsNullOrWhiteSpace(c.BusinessKey))
            .Select(c => c.BusinessKey)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        IReadOnlyDictionary<string, ExistingPurchaseSnapshot> existingMap =
            await _purchaseRepository.GetExistingSnapshotsByKeysAsync(keysToCheck, ct);

        DeduplicationReport dedupReport = DeduplicationAnalyzer.Analyze(candidates, existingMap);

        var previewItems = new List<PurchasePreviewItem>(dedupReport.Rows.Count);
        for (int i = 0; i < dedupReport.Rows.Count; i++)
        {
            DeduplicationRowResult r = dedupReport.Rows[i];
            var meta = rawMetadata[i];

            previewItems.Add(new PurchasePreviewItem(
                SourceRowNo: meta.Row.SourceRowNo,
                DocNo: meta.Voucher.DocNo,
                DocDate: meta.DocDate,
                SupplierRawName: meta.Voucher.SupplierRawName,
                SupplierResolvedName: meta.SupplierResolvedName,
                WarehouseName: meta.Row.WarehouseName,
                MaterialName: meta.Row.MaterialName,
                Spec: meta.Row.Spec,
                Unit: meta.Row.Unit,
                Quantity: meta.Row.Quantity,
                DeliveryWeight: meta.Row.DeliveryWeight,
                RefDocNo: meta.Row.RefDocNo,
                RefYearMonth: meta.Row.RefYearMonth,
                Remark: meta.Row.Remark,
                BusinessKey: meta.BusinessKey,
                ContentFingerprint: meta.Fingerprint,
                Bucket: r.Bucket,
                ExistingSnapshot: r.ExistingSnapshot,
                Reason: r.Reason,
                SourceVoucher: meta.Voucher,
                LineOrder: meta.Row.LineOrder,
                InferredPricingMode: meta.Row.InferredPricingMode,
                RemarkPricingKind: meta.Row.RemarkPricingKind,
                RemarkWarning: meta.Row.RemarkWarning));
        }

        var remarkWarnRows = previewItems.Where(x => !string.IsNullOrWhiteSpace(x.RemarkWarning)).ToList();
        if (remarkWarnRows.Count > 0)
        {
            string samples = string.Join("；", remarkWarnRows.Take(3).Select(x => $"第 {x.SourceRowNo} 行「{x.Remark}」"));
            string tail = remarkWarnRows.Count > 3 ? $" 等共 {remarkWarnRows.Count} 行" : string.Empty;
            warnings.Add($"【备注格式提示】检测到 {remarkWarnRows.Count} 行备注栏为非标准「如 1.2Kg/件」格式（{samples}{tail}），已在预检列表中高亮提示，默认按数量计价，请核对或按需切换计价方式。");
        }

        return new PurchaseImportPreview(
            workbook.FilePath,
            workbook.FileName,
            workbook.FileSha256,
            IsExactFileDuplicate: false,
            DuplicateBatchNo: null,
            DuplicateImportedAt: null,
            VoucherCount: workbook.Vouchers.Count,
            Items: previewItems,
            Warnings: warnings);
    }

    public async Task<PurchaseImportCommitResult> CommitImportAsync(
        PurchaseImportPreview preview,
        IReadOnlyDictionary<string, ConflictDecision>? conflictDecisions = null,
        CancellationToken ct = default,
        IReadOnlyDictionary<string, PricingMode>? pricingModeOverrides = null)
    {
        if (preview.IsExactFileDuplicate)
        {
            throw new InvalidOperationException($"该文件已在批次 {preview.DuplicateBatchNo} 导入过，禁止重复导入。");
        }

        if (preview.InvalidCount > 0)
        {
            throw new InvalidOperationException($"存在 {preview.InvalidCount} 条校验异常或文件内重复行，已阻断入库。");
        }

        var newItems = preview.Items.Where(i => i.Bucket == ImportRowBucket.New).ToList();
        var overwriteCandidates = new List<PurchasePreviewItem>();
        int skippedConflicts = 0;

        foreach (PurchasePreviewItem conflict in preview.Items.Where(i => i.Bucket == ImportRowBucket.Conflict))
        {
            ConflictDecision decision = conflictDecisions is not null
                && conflictDecisions.TryGetValue(conflict.BusinessKey, out ConflictDecision d)
                ? d
                : ConflictDecision.SkipKeepExisting;

            if (decision == ConflictDecision.OverwriteAndRecalculate)
            {
                if (conflict.ExistingSnapshot?.IsLocked == true)
                {
                    throw new InvalidOperationException($"明细 {conflict.BusinessKey} 已被对账锁定，禁止覆盖更新。");
                }

                overwriteCandidates.Add(conflict);
            }
            else
            {
                skippedConflicts++;
            }
        }

        int skippedCount = preview.DuplicateCount + skippedConflicts;
        if (newItems.Count == 0 && overwriteCandidates.Count == 0)
        {
            throw new InvalidOperationException("没有可写入的新增行或待覆盖冲突行。");
        }

        // 提交前自动在线热备份（在写事务外执行 VACUUM INTO）
        string? backupName = null;
        string? autoBackup = await _settingsRepository.GetAsync("auto_backup_before_import", ct);
        if (!string.Equals(autoBackup, "false", StringComparison.OrdinalIgnoreCase))
        {
            BackupInfo backup = await _backupService.CreateOnlineBackupAsync("BeforePurchaseImport", ct);
            backupName = backup.FileName;
        }

        // P0-1：全链路单连接单事务原子提交（复检SHA256与锁定状态 + 建供应商 + 建批次 + 新增明细 + 冲突覆盖 + 审计日志）
        return await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            ImportBatch? dupBatch = await _batchRepository.FindActiveBySha256Async(BatchType.Purchase, preview.FileSha256, token);
            if (dupBatch is not null)
            {
                throw new InvalidOperationException($"该文件已在批次 {dupBatch.BatchNo} 导入过，禁止重复导入。");
            }

            if (overwriteCandidates.Count > 0)
            {
                var latestSnapshots = await _purchaseRepository.GetExistingSnapshotsByKeysAsync(
                    overwriteCandidates.Select(c => c.BusinessKey).ToList(), token);
                foreach (PurchasePreviewItem conflict in overwriteCandidates)
                {
                    if (!latestSnapshots.TryGetValue(conflict.BusinessKey, out ExistingPurchaseSnapshot? snap))
                    {
                        throw new InvalidOperationException($"明细 {conflict.BusinessKey} 在预览后已被移除，请重新预检后再提交。");
                    }

                    if (snap.IsLocked)
                    {
                        throw new InvalidOperationException($"明细 {conflict.BusinessKey} 在预览后已被对账锁定，禁止覆盖更新。");
                    }

                    if (conflict.ExistingSnapshot is not null
                        && (snap.DocDate != conflict.ExistingSnapshot.DocDate
                            || !string.Equals(snap.SupplierName, conflict.ExistingSnapshot.SupplierName, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new InvalidOperationException($"明细 {conflict.BusinessKey} 的单据头（日期或供应商）已发生变化，请重新预检。");
                    }

                    // 阻止仅修改单据头（日期/供应商）的静默指纹覆盖：单据头变更必须先撤销原批次或单独处理
                    if ((snap.DocDate.HasValue && snap.DocDate.Value != conflict.DocDate)
                        || (!string.IsNullOrEmpty(snap.SupplierName) && !string.Equals(snap.SupplierName, conflict.SupplierResolvedName, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new InvalidOperationException(
                            $"单据 {conflict.DocNo} 的表头日期或供应商已变更（原：{snap.DocDate:yyyy-MM-dd} / {snap.SupplierName}，新：{conflict.DocDate:yyyy-MM-dd} / {conflict.SupplierResolvedName}）。为防止指纹与单据头失配，请先撤销原批次后再重新导入。");
                    }
                }
            }

            var supplierIds = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (string supName in newItems.Concat(overwriteCandidates)
                         .Select(i => i.SupplierResolvedName)
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                Supplier sup = await _supplierRepository.GetOrCreateByCanonicalNameAsync(supName, ct: token);
                supplierIds[supName] = sup.Id;
            }

            int insertedVoucherDistinct = newItems
                .Select(i => TextNormalizer.NormalizeKeySegment(i.DocNo))
                .Distinct(StringComparer.Ordinal)
                .Count();
            string batchNo = $"IMP-P-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";
            long batchId = await _batchRepository.CreateAsync(new ImportBatch
            {
                BatchNo = batchNo,
                BatchType = BatchType.Purchase,
                SourceFile = preview.FileName,
                FileSha256 = preview.FileSha256,
                VoucherCount = insertedVoucherDistinct,
                TotalRows = preview.Items.Count,
                InsertedRows = newItems.Count,
                UpdatedRows = overwriteCandidates.Count,
                SkippedRows = skippedCount,
                Status = BatchStatus.Active
            }, token);

            var groupedNew = newItems
                .GroupBy(i => TextNormalizer.NormalizeKeySegment(i.DocNo), StringComparer.Ordinal)
                .Select(g =>
                {
                    PurchasePreviewItem first = g.First();
                    ParsedPurchaseVoucherBlock src = first.SourceVoucher;
                    var voucher = new PurchaseVoucher
                    {
                        DocNo = TextNormalizer.NormalizeKeySegment(src.DocNo),
                        DocDate = first.DocDate,
                        DocType = src.DocType,
                        SupplierId = supplierIds[first.SupplierResolvedName],
                        SettlementUnit = src.SettlementUnit,
                        InvoiceNo = src.InvoiceNo,
                        AuditStatus = src.AuditStatus,
                        Maker = src.Maker,
                        Auditor = src.Auditor,
                        Summary = src.Summary,
                        FirstBatchId = batchId
                    };

                    IReadOnlyList<PurchaseItem> items = g
                        .OrderBy(x => x.LineOrder)
                        .Select(x => new PurchaseItem
                        {
                            ImportBatchId = batchId,
                            LineOrder = x.LineOrder,
                            SourceRowNo = x.SourceRowNo,
                            WarehouseName = x.WarehouseName,
                            MaterialName = x.MaterialName,
                            Spec = x.Spec,
                            Unit = x.Unit,
                            Quantity = FinanceMath.RoundMetric(x.Quantity),
                            DeliveryWeight = x.DeliveryWeight.HasValue ? FinanceMath.RoundMetric(x.DeliveryWeight.Value) : null,
                            PricingMode = pricingModeOverrides is not null && pricingModeOverrides.TryGetValue(x.BusinessKey, out PricingMode overrideMode)
                                ? overrideMode
                                : x.InferredPricingMode,
                            RefDocNo = x.RefDocNo,
                            RefYearMonth = x.RefYearMonth,
                            Remark = x.Remark,
                            BusinessKey = x.BusinessKey,
                            ContentFingerprint = x.ContentFingerprint,
                            CalcStatus = CalcStatus.Pending,
                            ReconcileStatus = ReconcileStatus.Unreconciled,
                            IsLocked = false
                        })
                        .ToList();

                    return (voucher, items);
                })
                .ToList();

            (int insertedVouchers, int insertedItems) = await _purchaseRepository.BulkInsertVouchersAndItemsAsync(groupedNew, token);

            int updatedItems = 0;
            if (overwriteCandidates.Count > 0)
            {
                var overwrites = overwriteCandidates
                    .Select(c => (c.ExistingSnapshot!.ItemId, new PurchaseItem
                    {
                        ImportBatchId = batchId,
                        WarehouseName = c.WarehouseName,
                        MaterialName = c.MaterialName,
                        Spec = c.Spec,
                        Unit = c.Unit,
                        Quantity = FinanceMath.RoundMetric(c.Quantity),
                        DeliveryWeight = c.DeliveryWeight.HasValue ? FinanceMath.RoundMetric(c.DeliveryWeight.Value) : null,
                        PricingMode = pricingModeOverrides is not null && pricingModeOverrides.TryGetValue(c.BusinessKey, out PricingMode overrideMode)
                            ? overrideMode
                            : c.InferredPricingMode,
                        RefDocNo = c.RefDocNo,
                        RefYearMonth = c.RefYearMonth,
                        Remark = c.Remark,
                        ContentFingerprint = c.ContentFingerprint,
                        CalcStatus = CalcStatus.Pending
                    }))
                    .ToList();

                updatedItems = await _purchaseRepository.ApplyConflictOverwritesAsync(overwrites, token);
            }

            await _auditLogRepository.AppendAsync(
                "IMPORT_PURCHASE",
                batchNo,
                $"导入采购开单 {preview.FileName}：新增单据 {insertedVouchers} 张、新增明细 {insertedItems} 行、覆盖冲突 {updatedItems} 行、跳过重复 {skippedCount} 行",
                token);

            return new PurchaseImportCommitResult(
                batchId,
                batchNo,
                insertedVouchers,
                insertedItems,
                updatedItems,
                skippedCount,
                backupName);
        }, ct);
    }

    public Task<IReadOnlyList<ImportBatch>> GetRecentBatchesAsync(int limit = 50, CancellationToken ct = default) =>
        _batchRepository.GetRecentAsync(limit, ct);

    public async Task<int> RevertBatchAsync(long batchId, string batchNo, CancellationToken ct = default)
    {
        if (!await _purchaseRepository.CanRevertBatchAsync(batchId, ct))
        {
            throw new InvalidOperationException($"批次 {batchNo} 中包含已核销锁定的采购明细，无法撤销。");
        }

        await _backupService.CreateOnlineBackupAsync($"BeforeRevert_{batchNo}", ct);
        int deleted = await _purchaseRepository.RevertBatchItemsAsync(batchId, ct);
        await _auditLogRepository.AppendAsync(
            "REVERT_BATCH",
            batchNo,
            $"已撤销导入批次 {batchNo}，删除 {deleted} 条采购明细并清理空单据。",
            ct);
        return deleted;
    }
}
