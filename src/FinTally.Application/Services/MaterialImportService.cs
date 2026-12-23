using System.Globalization;
using System.Text.RegularExpressions;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Engines;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Application.Services;

public sealed partial class MaterialImportService
{
    [GeneratedRegex(@"^(?<spec>.+?)/(?<note>[\u4e00-\u9fa5].*)$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingChineseNoteRegex();

    private readonly IMaterialMasterParser _parser;
    private readonly ISupplierRepository _supplierRepository;
    private readonly IMaterialRepository _materialRepository;
    private readonly IImportBatchRepository _batchRepository;
    private readonly IBackupService _backupService;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IAuditLogRepository _auditLogRepository;
    private readonly IUnitOfWork _unitOfWork;

    public MaterialImportService(
        IMaterialMasterParser parser,
        ISupplierRepository supplierRepository,
        IMaterialRepository materialRepository,
        IImportBatchRepository batchRepository,
        IBackupService backupService,
        ISettingsRepository settingsRepository,
        IAuditLogRepository auditLogRepository,
        IUnitOfWork unitOfWork)
    {
        _parser = parser;
        _supplierRepository = supplierRepository;
        _materialRepository = materialRepository;
        _batchRepository = batchRepository;
        _backupService = backupService;
        _settingsRepository = settingsRepository;
        _auditLogRepository = auditLogRepository;
        _unitOfWork = unitOfWork;
    }

    public Task<IReadOnlyList<MaterialPriceRuleView>> QueryRulesAsync(
        long? supplierId = null,
        string? keyword = null,
        bool includeVoided = false,
        CancellationToken ct = default) =>
        _materialRepository.QueryPriceRuleViewsAsync(supplierId, keyword, includeVoided, ct);

    public async Task<MaterialImportPreview> PreviewImportAsync(
        string filePath,
        IReadOnlyDictionary<string, SupplierResolutionChoice>? supplierResolutions = null,
        bool stripSlashChineseSuffix = false,
        bool updateExistingPendingPrices = true,
        CancellationToken ct = default)
    {
        ParsedMaterialWorkbook rawWorkbook = await _parser.ParseAsync(filePath, ct);

        // P1-7：可选自动剥离规格末尾「/中文说明」并转存至备注
        IReadOnlyList<ParsedMaterialPriceRow> rows = stripSlashChineseSuffix
            ? rawWorkbook.Rows.Select(ApplyStripSlashChineseSuffix).ToList()
            : rawWorkbook.Rows;

        ImportBatch? dupBatch = await _batchRepository.FindActiveBySha256Async(
            BatchType.Material, rawWorkbook.FileSha256, ct);
        if (dupBatch is not null)
        {
            return new MaterialImportPreview(
                rawWorkbook.FilePath,
                rawWorkbook.FileName,
                rawWorkbook.FileSha256,
                IsExactFileDuplicate: true,
                DuplicateBatchNo: dupBatch.BatchNo,
                DuplicateImportedAt: dupBatch.ImportedAt,
                Rows: rows,
                UnresolvedSuppliers: [],
                RangeCheckReport: new DateRangeCheckReport([], []),
                Warnings: [.. rawWorkbook.FileWarnings, $"该物料文件已于 {dupBatch.ImportedAt} 在批次 {dupBatch.BatchNo} 导入过。"]);
        }

        IReadOnlyList<SupplierWithAliases> allSuppliers = await _supplierRepository.GetAllWithAliasesAsync(ct);
        var allSuppliersById = allSuppliers.ToDictionary(s => s.SupplierId);
        var supplierLookup = BuildSupplierLookup(allSuppliers);

        var unresolvedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var resolvedSupplierInfoByRaw = new Dictionary<string, (long? SupplierId, string GroupKey, string DisplayName)>(StringComparer.OrdinalIgnoreCase);

        var ciResolutions = supplierResolutions is null
            ? null
            : new Dictionary<string, SupplierResolutionChoice>(supplierResolutions, StringComparer.OrdinalIgnoreCase);

        foreach (ParsedMaterialPriceRow row in rows)
        {
            ct.ThrowIfCancellationRequested();
            string normSup = TextNormalizer.NormalizeSupplierName(row.SupplierRawName);
            if (string.IsNullOrEmpty(normSup)) continue;

            if (supplierLookup.TryGetValue(normSup, out SupplierWithAliases? known))
            {
                resolvedSupplierInfoByRaw[normSup] = (known.SupplierId, $"SUP:{known.SupplierId}", known.CanonicalName);
            }
            else if (ciResolutions is not null && ciResolutions.TryGetValue(normSup, out SupplierResolutionChoice? choice))
            {
                if (choice.BindToExistingSupplierId.HasValue)
                {
                    SupplierWithAliases? target = allSuppliersById.GetValueOrDefault(choice.BindToExistingSupplierId.Value);
                    string display = target?.CanonicalName ?? normSup;
                    resolvedSupplierInfoByRaw[normSup] = (choice.BindToExistingSupplierId.Value, $"SUP:{choice.BindToExistingSupplierId.Value}", display);
                }
                else
                {
                    string newCanonical = string.IsNullOrWhiteSpace(choice.NewCanonicalName)
                        ? normSup
                        : TextNormalizer.NormalizeSupplierName(choice.NewCanonicalName);
                    if (supplierLookup.TryGetValue(newCanonical, out SupplierWithAliases? existingByNewName))
                    {
                        resolvedSupplierInfoByRaw[normSup] = (existingByNewName.SupplierId, $"SUP:{existingByNewName.SupplierId}", existingByNewName.CanonicalName);
                    }
                    else
                    {
                        resolvedSupplierInfoByRaw[normSup] = (null, $"NEW:{TextNormalizer.NormalizeKeySegment(newCanonical)}", newCanonical);
                    }
                }
            }
            else
            {
                unresolvedCounts[normSup] = unresolvedCounts.GetValueOrDefault(normSup) + 1;
                resolvedSupplierInfoByRaw[normSup] = (null, $"NEW:{TextNormalizer.NormalizeKeySegment(normSup)}", normSup);
            }
        }

        var unresolvedList = unresolvedCounts
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv =>
            {
                SupplierWithAliases? suggested = allSuppliers.FirstOrDefault(s =>
                    s.CanonicalName.Contains(kv.Key, StringComparison.OrdinalIgnoreCase)
                    || kv.Key.Contains(s.CanonicalName, StringComparison.OrdinalIgnoreCase));

                return new UnresolvedSupplierItem(
                    kv.Key,
                    kv.Value,
                    suggested?.SupplierId,
                    suggested?.CanonicalName);
            })
            .ToList();

        // P1-1：智能待批单价补录匹配（同供应商 + 同规格 + 同起止日期且库内单价为空，允许直接补价更新，不误报区间重叠！）
        IReadOnlyList<MaterialPriceRuleView> existingRules =
            await _materialRepository.QueryPriceRuleViewsAsync(includeVoided: false, ct: ct);

        var pendingExistingBySignature = new Dictionary<string, MaterialPriceRuleView>(StringComparer.Ordinal);
        if (updateExistingPendingPrices)
        {
            foreach (MaterialPriceRuleView ex in existingRules.Where(r => !r.UnitPrice.HasValue))
            {
                string sig = BuildExactIntervalSignature(ex.SupplierId, ex.SpecCode, ex.EffectiveFrom, ex.EffectiveTo);
                pendingExistingBySignature.TryAdd(sig, ex);
            }
        }

        var pendingUpdatesByRowNo = new Dictionary<int, long>();
        var supersededExistingRuleIds = new HashSet<long>();

        if (updateExistingPendingPrices && pendingExistingBySignature.Count > 0)
        {
            foreach (ParsedMaterialPriceRow row in rows)
            {
                if (row.IsVoided || !string.IsNullOrWhiteSpace(row.ValidationError)
                    || !row.UnitPrice.HasValue || !row.EffectiveFrom.HasValue || !row.EffectiveTo.HasValue)
                {
                    continue;
                }

                string normSup = TextNormalizer.NormalizeSupplierName(row.SupplierRawName);
                if (resolvedSupplierInfoByRaw.TryGetValue(normSup, out var info) && info.SupplierId.HasValue)
                {
                    string sig = BuildExactIntervalSignature(info.SupplierId.Value, row.NormalizedSpecCode, row.EffectiveFrom.Value, row.EffectiveTo.Value);
                    if (pendingExistingBySignature.TryGetValue(sig, out MaterialPriceRuleView? matchedPending)
                        && supersededExistingRuleIds.Add(matchedPending.RuleId))
                    {
                        pendingUpdatesByRowNo[row.SourceRowNo] = matchedPending.RuleId;
                    }
                }
            }
        }

        var affectedGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (ParsedMaterialPriceRow row in rows)
        {
            if (row.IsVoided || !string.IsNullOrWhiteSpace(row.ValidationError)
                || !row.EffectiveFrom.HasValue || !row.EffectiveTo.HasValue)
            {
                continue;
            }

            string normSup = TextNormalizer.NormalizeSupplierName(row.SupplierRawName);
            string supKey = resolvedSupplierInfoByRaw.TryGetValue(normSup, out var mapped)
                ? mapped.GroupKey
                : $"NEW:{TextNormalizer.NormalizeKeySegment(normSup)}";
            affectedGroups.Add($"{supKey}|{row.NormalizedSpecCode}");
        }

        // 扫描线区间重叠与断档检测（仅纳入本次导入涉及的供应商+物料组，避免库内无关历史冲突全局阻断导入）
        var entries = new List<PriceRangeEntry>(rows.Count * 2);
        foreach (MaterialPriceRuleView existing in existingRules)
        {
            if (supersededExistingRuleIds.Contains(existing.RuleId)) continue;

            string groupKey = $"SUP:{existing.SupplierId}|{TextNormalizer.NormalizeKeySegment(existing.SpecCode)}";
            if (!affectedGroups.Contains(groupKey)) continue;

            entries.Add(new PriceRangeEntry(
                SourceTag: $"库内规则#{existing.RuleId}",
                GroupKey: groupKey,
                SupplierDisplay: existing.SupplierName,
                SpecDisplay: existing.SpecCode,
                EffectiveFrom: existing.EffectiveFrom,
                EffectiveTo: existing.EffectiveTo,
                IsVoided: existing.IsVoided));
        }

        foreach (ParsedMaterialPriceRow row in rows)
        {
            if (row.IsVoided || !string.IsNullOrWhiteSpace(row.ValidationError)
                || !row.EffectiveFrom.HasValue || !row.EffectiveTo.HasValue)
            {
                continue;
            }

            string normSup = TextNormalizer.NormalizeSupplierName(row.SupplierRawName);
            (long? _, string supKey, string supDisplay) = resolvedSupplierInfoByRaw.TryGetValue(normSup, out var mapped)
                ? mapped
                : (null, $"NEW:{TextNormalizer.NormalizeKeySegment(normSup)}", normSup);

            string groupKey = $"{supKey}|{row.NormalizedSpecCode}";
            entries.Add(new PriceRangeEntry(
                SourceTag: $"文件第{row.SourceRowNo}行",
                GroupKey: groupKey,
                SupplierDisplay: supDisplay,
                SpecDisplay: row.RawSpecText,
                EffectiveFrom: row.EffectiveFrom.Value,
                EffectiveTo: row.EffectiveTo.Value,
                IsVoided: false));
        }

        DateRangeCheckReport rangeReport = DateRangeOverlapChecker.Check(entries);

        var warnings = new List<string>(rawWorkbook.FileWarnings);
        if (pendingUpdatesByRowNo.Count > 0)
        {
            warnings.Add($"智能补价：识别到 {pendingUpdatesByRowNo.Count} 条将直接补录更新库内已有「待批价格」规则（同供应商/同规格/同区间）。");
        }

        int pendingPriceCount = rows.Count(r => !r.IsVoided && string.IsNullOrWhiteSpace(r.ValidationError) && !r.UnitPrice.HasValue);
        if (pendingPriceCount > 0)
        {
            warnings.Add($"检测到 {pendingPriceCount} 条物料尚未填写批准单价（将按“待批价格”入库，后续可在物料页编辑或再次导入补全）。");
        }

        int voidedCount = rows.Count(r => r.IsVoided);
        if (voidedCount > 0)
        {
            warnings.Add($"检测到 {voidedCount} 条含「作废」标记的规格行，入库时将自动标为作废并不参与核算。");
        }

        return new MaterialImportPreview(
            rawWorkbook.FilePath,
            rawWorkbook.FileName,
            rawWorkbook.FileSha256,
            IsExactFileDuplicate: false,
            DuplicateBatchNo: null,
            DuplicateImportedAt: null,
            Rows: rows,
            UnresolvedSuppliers: unresolvedList,
            RangeCheckReport: rangeReport,
            Warnings: warnings,
            PendingPriceUpdatesByRowNo: pendingUpdatesByRowNo);
    }

    public async Task<MaterialImportCommitResult> CommitImportAsync(
        MaterialImportPreview preview,
        IReadOnlyDictionary<string, SupplierResolutionChoice>? supplierResolutions = null,
        bool stripSlashChineseSuffix = false,
        bool updateExistingPendingPrices = true,
        CancellationToken ct = default)
    {
        MaterialImportPreview verified = await PreviewImportAsync(
            preview.FilePath, supplierResolutions, stripSlashChineseSuffix, updateExistingPendingPrices, ct);

        if (!string.Equals(verified.FileSha256, preview.FileSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("目标文件在预览后已被修改，请重新预检后再提交入库。");
        }

        if (verified.IsExactFileDuplicate)
        {
            throw new InvalidOperationException($"该文件已在批次 {verified.DuplicateBatchNo} 导入过，禁止重复导入。");
        }

        if (verified.InvalidCount > 0)
        {
            throw new InvalidOperationException($"存在 {verified.InvalidCount} 条校验失败的物料行，请修正后重新导入。");
        }

        if (verified.RangeCheckReport.HasConflicts)
        {
            throw new InvalidOperationException($"检测到 {verified.RangeCheckReport.Conflicts.Count} 处有效日期区间重叠冲突，已拦截入库。");
        }

        string? backupName = null;
        string? autoBackup = await _settingsRepository.GetAsync("auto_backup_before_import", ct);
        if (!string.Equals(autoBackup, "false", StringComparison.OrdinalIgnoreCase))
        {
            BackupInfo backup = await _backupService.CreateOnlineBackupAsync("BeforeMaterialImport", ct);
            backupName = backup.FileName;
        }

        return await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            var supplierIdMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawName in verified.Rows
                         .Select(r => TextNormalizer.NormalizeSupplierName(r.SupplierRawName))
                         .Where(s => !string.IsNullOrEmpty(s))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                Supplier? found = await _supplierRepository.FindByNameOrAliasAsync(rawName, token);
                if (found is not null)
                {
                    supplierIdMap[rawName] = found.Id;
                    continue;
                }

                if (supplierResolutions is not null && supplierResolutions.TryGetValue(rawName, out SupplierResolutionChoice? choice))
                {
                    if (choice.BindToExistingSupplierId.HasValue)
                    {
                        await _supplierRepository.AddAliasAsync(choice.BindToExistingSupplierId.Value, rawName, token);
                        supplierIdMap[rawName] = choice.BindToExistingSupplierId.Value;
                        continue;
                    }

                    string canonical = string.IsNullOrWhiteSpace(choice.NewCanonicalName)
                        ? rawName
                        : TextNormalizer.NormalizeSupplierName(choice.NewCanonicalName);
                    Supplier created = await _supplierRepository.GetOrCreateByCanonicalNameAsync(canonical, ct: token);
                    if (!string.Equals(created.CanonicalName, rawName, StringComparison.OrdinalIgnoreCase))
                    {
                        await _supplierRepository.AddAliasAsync(created.Id, rawName, token);
                    }

                    supplierIdMap[rawName] = created.Id;
                }
                else
                {
                    Supplier created = await _supplierRepository.GetOrCreateByCanonicalNameAsync(rawName, ct: token);
                    supplierIdMap[rawName] = created.Id;
                }
            }

            IReadOnlyDictionary<int, long> pendingUpdatesMap = verified.PendingPriceUpdatesByRowNo
                ?? new Dictionary<int, long>();

            string batchNo = $"IMP-M-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";
            int voidedCount = verified.Rows.Count(r => r.IsVoided);
            int updateCount = pendingUpdatesMap.Count;
            int insertCount = verified.ValidActiveCount + voidedCount - updateCount;

            long batchId = await _batchRepository.CreateAsync(new ImportBatch
            {
                BatchNo = batchNo,
                BatchType = BatchType.Material,
                SourceFile = verified.FileName,
                FileSha256 = verified.FileSha256,
                VoucherCount = 0,
                TotalRows = verified.TotalCount,
                InsertedRows = insertCount,
                UpdatedRows = updateCount,
                SkippedRows = 0,
                Status = BatchStatus.Active
            }, token);

            var materialCache = new Dictionary<string, long>(StringComparer.Ordinal);
            var rulesToInsert = new List<MaterialPriceRule>(verified.Rows.Count);
            var pendingUpdates = new List<(long RuleId, decimal UnitPrice, decimal TaxRate, decimal DrawingWeight, string? PriceRemark)>();

            foreach (ParsedMaterialPriceRow row in verified.Rows)
            {
                if (!row.IsVoided && !string.IsNullOrWhiteSpace(row.ValidationError))
                {
                    continue;
                }

                if (pendingUpdatesMap.TryGetValue(row.SourceRowNo, out long existingPendingRuleId)
                    && row.UnitPrice.HasValue)
                {
                    pendingUpdates.Add((existingPendingRuleId, row.UnitPrice.Value, row.TaxRate ?? 0m, row.DrawingWeight, row.PriceRemark));
                    continue;
                }

                string normSup = TextNormalizer.NormalizeSupplierName(row.SupplierRawName);
                if (!supplierIdMap.TryGetValue(normSup, out long supplierId))
                {
                    continue;
                }

                if (!materialCache.TryGetValue(row.NormalizedSpecCode, out long materialId))
                {
                    Material mat = await _materialRepository.GetOrCreateAsync(row.NormalizedSpecCode, row.MaterialName, "件", token);
                    materialId = mat.Id;
                    materialCache[row.NormalizedSpecCode] = materialId;
                }

                DateOnly effFrom = row.EffectiveFrom ?? new DateOnly(2000, 1, 1);
                DateOnly effTo = row.EffectiveTo ?? new DateOnly(9999, 12, 31);
                if (effFrom > effTo) effTo = effFrom;

                rulesToInsert.Add(new MaterialPriceRule
                {
                    SourceSeqNo = row.SourceSeqNo,
                    IssueDate = row.IssueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    SupplierId = supplierId,
                    MaterialId = materialId,
                    RawSpecText = row.RawSpecText,
                    PricingMode = row.PricingMode,
                    DrawingWeight = row.DrawingWeight,
                    UnitPrice = row.UnitPrice,
                    TaxRate = row.TaxRate ?? 0m,
                    EffectiveFrom = effFrom,
                    EffectiveTo = effTo,
                    PriceRemark = row.PriceRemark,
                    SupplierAgreed = row.SupplierAgreed,
                    AgreedAt = row.AgreedAt,
                    ConfirmRemark = row.ConfirmRemark,
                    IsVoided = row.IsVoided,
                    ImportBatchId = batchId
                });
            }

            int updatedPending = await _materialRepository.UpdatePendingRulePricesBatchAsync(pendingUpdates, token);
            int inserted = await _materialRepository.InsertPriceRulesBatchAsync(rulesToInsert, token);

            await _auditLogRepository.AppendAsync(
                "IMPORT_MATERIAL",
                batchNo,
                $"导入物料价格表 {verified.FileName}：新增 {inserted} 条、补价更新 {updatedPending} 条（含作废 {voidedCount} 条、待批价格 {verified.PendingPriceCount} 条）",
                token);

            return new MaterialImportCommitResult(batchId, batchNo, inserted, voidedCount, verified.PendingPriceCount, backupName, updatedPending);
        }, ct);
    }

    public async Task UpdatePriceRuleAsync(MaterialPriceRuleUpdateRequest request, CancellationToken ct = default)
    {
        if (request.EffectiveFrom > request.EffectiveTo)
        {
            throw new ArgumentException("起始日期不能晚于终止日期。");
        }

        if (request.DrawingWeight < 0m)
        {
            throw new ArgumentException("图纸重量不能为负数。");
        }

        decimal roundedDrawingWeight = FinanceMath.RoundMetric(request.DrawingWeight);
        if (request.PricingMode == PricingMode.WeightCappedKg && roundedDrawingWeight <= 0m)
        {
            throw new ArgumentException("公斤封顶模式下图纸重量必须大于 0。");
        }

        if (request.UnitPrice.HasValue && request.UnitPrice.Value < 0m)
        {
            throw new ArgumentException("批准含税单价不能为负数。");
        }

        decimal? roundedUnitPrice = request.UnitPrice.HasValue ? FinanceMath.RoundMetric(request.UnitPrice.Value) : null;
        decimal roundedTaxRate = FinanceMath.RoundTaxRate(request.TaxRate);

        if (roundedTaxRate < 0m || roundedTaxRate > 1m)
        {
            throw new ArgumentException("税率必须在 0 ~ 1 之间（如 0.13 代表 13%）。");
        }

        MaterialPriceRuleUpdateRequest normalizedRequest = request with
        {
            DrawingWeight = roundedDrawingWeight,
            UnitPrice = roundedUnitPrice,
            TaxRate = roundedTaxRate
        };

        MaterialPriceRuleView current = await _materialRepository.GetPriceRuleViewByIdAsync(normalizedRequest.RuleId, ct)
            ?? throw new InvalidOperationException($"找不到价格规则 #{normalizedRequest.RuleId}。");

        if (!current.IsVoided)
        {
            IReadOnlyList<MaterialPriceRuleView> groupRules = await _materialRepository.QueryPriceRuleViewsBySupplierAndMaterialAsync(
                current.SupplierId, current.MaterialId, includeVoided: false, ct: ct);

            var siblings = groupRules
                .Where(r => !r.IsVoided && r.RuleId != normalizedRequest.RuleId)
                .Select(r => new PriceRangeEntry($"规则#{r.RuleId}", "G", r.SupplierName, r.SpecCode, r.EffectiveFrom, r.EffectiveTo, false))
                .Append(new PriceRangeEntry("本次编辑", "G", current.SupplierName, current.SpecCode, normalizedRequest.EffectiveFrom, normalizedRequest.EffectiveTo, false))
                .ToList();

            DateRangeCheckReport report = DateRangeOverlapChecker.Check(siblings);
            if (report.HasConflicts)
            {
                throw new InvalidOperationException($"修改失败：{report.Conflicts[0].Message}");
            }
        }

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            bool updated = await _materialRepository.UpdatePriceRuleAsync(normalizedRequest, token);
            if (!updated)
            {
                throw new InvalidOperationException($"价格规则 #{normalizedRequest.RuleId} 不存在或已失效，未执行更新。");
            }

            int invalidated = await _materialRepository.InvalidateCalculationsByPriceRuleAsync(normalizedRequest.RuleId, token);
            await _auditLogRepository.AppendAsync(
                "MATERIAL_RULE_UPDATE",
                $"Rule#{normalizedRequest.RuleId}",
                $"编辑价格规则 #{normalizedRequest.RuleId}（{current.SupplierName} / {current.SpecCode}）：单价={(normalizedRequest.UnitPrice.HasValue ? FinanceMath.FormatMetric(normalizedRequest.UnitPrice.Value) : "待批")}，图重={FinanceMath.FormatMetric(normalizedRequest.DrawingWeight)}，税率={FinanceMath.FormatExact(normalizedRequest.TaxRate * 100m)}%，区间={normalizedRequest.EffectiveFrom:yyyy-MM-dd}~{normalizedRequest.EffectiveTo:yyyy-MM-dd}" + (invalidated > 0 ? $"（已将 {invalidated} 条未锁定关联明细重置为待核算）" : string.Empty),
                token);
        }, ct);
    }

    public async Task SetRuleVoidedAsync(long ruleId, bool isVoided, CancellationToken ct = default)
    {
        MaterialPriceRuleView target = await _materialRepository.GetPriceRuleViewByIdAsync(ruleId, ct)
            ?? throw new InvalidOperationException($"找不到价格规则 #{ruleId}。");

        if (target.IsVoided == isVoided)
        {
            return;
        }

        if (!isVoided)
        {
            // 恢复生效前需校验规则自身有效性及区间不与已有有效规则重叠（排除自身）
            if (target.EffectiveFrom > target.EffectiveTo)
            {
                throw new InvalidOperationException("无法恢复生效：该规则起始日期晚于终止日期，请先编辑修正。");
            }

            if (target.TaxRate < 0m || target.TaxRate > 1m)
            {
                throw new InvalidOperationException("无法恢复生效：该规则税率无效，请先编辑修正。");
            }

            if (target.PricingMode == PricingMode.WeightCappedKg && FinanceMath.RoundMetric(target.DrawingWeight) <= 0m)
            {
                throw new InvalidOperationException("无法恢复生效：公斤封顶规则必须维护大于 0 的图纸重量，请先编辑修正。");
            }

            IReadOnlyList<MaterialPriceRuleView> groupRules = await _materialRepository.QueryPriceRuleViewsBySupplierAndMaterialAsync(
                target.SupplierId, target.MaterialId, includeVoided: false, ct: ct);

            var checkList = groupRules
                .Where(r => !r.IsVoided && r.RuleId != ruleId)
                .Append(target)
                .Select(r => new PriceRangeEntry($"规则#{r.RuleId}", "G", r.SupplierName, r.SpecCode, r.EffectiveFrom, r.EffectiveTo, false))
                .ToList();

            DateRangeCheckReport report = DateRangeOverlapChecker.Check(checkList);
            if (report.HasConflicts)
            {
                throw new InvalidOperationException($"无法恢复生效：{report.Conflicts[0].Message}");
            }
        }

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            bool changed = await _materialRepository.SetPriceRuleVoidedAsync(ruleId, isVoided, token);
            if (!changed)
            {
                return;
            }

            int invalidated = isVoided
                ? await _materialRepository.InvalidateCalculationsByPriceRuleAsync(ruleId, token)
                : 0;

            await _auditLogRepository.AppendAsync(
                isVoided ? "MATERIAL_RULE_VOID" : "MATERIAL_RULE_RESTORE",
                $"Rule#{ruleId}",
                isVoided
                    ? $"已作废价格规则 #{ruleId}" + (invalidated > 0 ? $"（已将 {invalidated} 条未锁定关联明细重置为待核算）" : string.Empty)
                    : $"已恢复价格规则 #{ruleId} 为有效状态",
                token);
        }, ct);
    }

    public async Task DeleteRuleAsync(long ruleId, CancellationToken ct = default)
    {
        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            bool deleted = await _materialRepository.DeletePriceRuleAsync(ruleId, token);
            if (deleted)
            {
                await _auditLogRepository.AppendAsync("MATERIAL_RULE_DELETE", $"Rule#{ruleId}", $"已删除未被引用的价格规则 #{ruleId}", token);
            }
        }, ct);
    }

    public async Task<int> RevertMaterialBatchAsync(long batchId, string batchNo, CancellationToken ct = default)
    {
        if (!await _materialRepository.CanRevertMaterialBatchAsync(batchId, ct))
        {
            throw new InvalidOperationException($"物料批次 {batchNo} 的价格规则已被核算结果引用，禁止撤销。");
        }

        await _backupService.CreateOnlineBackupAsync($"BeforeRevertMat_{batchNo}", ct);
        int deleted = await _materialRepository.RevertMaterialBatchAsync(batchId, ct);
        await _auditLogRepository.AppendAsync("REVERT_MATERIAL_BATCH", batchNo, $"已撤销物料导入批次 {batchNo}，删除 {deleted} 条价格规则。", ct);
        return deleted;
    }

    private static ParsedMaterialPriceRow ApplyStripSlashChineseSuffix(ParsedMaterialPriceRow row)
    {
        if (row.IsVoided) return row;
        Match m = TrailingChineseNoteRegex().Match(row.RawSpecText);
        if (!m.Success) return row;

        string cleanSpec = m.Groups["spec"].Value.Trim();
        string note = m.Groups["note"].Value.Trim();
        string mergedRemark = string.IsNullOrWhiteSpace(row.PriceRemark) ? note : $"{row.PriceRemark}；{note}";

        return row with
        {
            NormalizedSpecCode = TextNormalizer.ResolveMaterialLookupKey(cleanSpec, row.MaterialName),
            PriceRemark = mergedRemark,
            AdvisoryWarning = $"已自动剥离后缀「/{note}」并移入备注，匹配图号：{cleanSpec}"
        };
    }

    private static string BuildExactIntervalSignature(long supplierId, string specCode, DateOnly from, DateOnly to) =>
        $"{supplierId}|{TextNormalizer.NormalizeKeySegment(specCode)}|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}";

    private static Dictionary<string, SupplierWithAliases> BuildSupplierLookup(IReadOnlyList<SupplierWithAliases> suppliers)
    {
        var map = new Dictionary<string, SupplierWithAliases>(StringComparer.OrdinalIgnoreCase);
        foreach (SupplierWithAliases sup in suppliers)
        {
            map[sup.CanonicalName] = sup;
            foreach (string alias in sup.Aliases)
            {
                map[alias] = sup;
            }
        }

        return map;
    }
}
