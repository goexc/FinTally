using System.Diagnostics;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Engines;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Application.Services;

/// <summary>
/// 财务核算编排服务：
/// 1. 内存构建「供应商 + 规格型号」价格索引，杜绝 N+1 查询，支持 10 万行秒级批量核算；
/// 2. 按引用单号「年度-月份」优先匹配价格有效区间（缺失时回退单据日期），生成不可变核算快照；
/// 3. 自动跳过已核销锁定 (is_locked = 1) 记录，防止修改历史确认账目；
/// 4. 支持缺重补录自动重算、冲突价格人工裁决及平铺/标准采购开单双模式导出。
/// </summary>
public sealed class AccountingService
{
    private readonly IPurchaseRepository _purchaseRepository;
    private readonly IMaterialRepository _materialRepository;
    private readonly IFormatAExcelCodec _formatACodec;
    private readonly IAccountingFlatExporter _flatExporter;
    private readonly IDeliveryWeightBatchParser _weightBatchParser;
    private readonly IAuditLogRepository _auditLogRepository;

    public AccountingService(
        IPurchaseRepository purchaseRepository,
        IMaterialRepository materialRepository,
        IFormatAExcelCodec formatACodec,
        IAccountingFlatExporter flatExporter,
        IDeliveryWeightBatchParser weightBatchParser,
        IAuditLogRepository auditLogRepository)
    {
        _purchaseRepository = purchaseRepository;
        _materialRepository = materialRepository;
        _formatACodec = formatACodec;
        _flatExporter = flatExporter;
        _weightBatchParser = weightBatchParser;
        _auditLogRepository = auditLogRepository;
    }

    public async Task<AccountingRunSummary> RunCalculationAsync(
        AccountingRunFilter filter,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        IReadOnlyList<PurchaseCalculationCandidate> candidates =
            await _purchaseRepository.QueryCalculationCandidatesAsync(filter, ct);

        if (candidates.Count == 0)
        {
            sw.Stop();
            return new AccountingRunSummary(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, sw.ElapsedMilliseconds);
        }

        // 一次性加载全部有效物料价格规则并按 (SupplierId, NormSpecCode) 构建内存字典
        IReadOnlyList<MaterialPriceRuleView> ruleViews =
            await _materialRepository.QueryPriceRuleViewsAsync(filter.SupplierId, includeVoided: false, ct: ct);

        var rulesByKey = new Dictionary<(long SupplierId, string SpecCode), List<MaterialPriceRule>>();
        foreach (MaterialPriceRuleView rv in ruleViews)
        {
            (long, string) key = (rv.SupplierId, TextNormalizer.NormalizeKeySegment(rv.SpecCode));
            if (!rulesByKey.TryGetValue(key, out List<MaterialPriceRule>? list))
            {
                list = [];
                rulesByKey[key] = list;
            }

            list.Add(new MaterialPriceRule
            {
                Id = rv.RuleId,
                SupplierId = rv.SupplierId,
                MaterialId = rv.MaterialId,
                RawSpecText = rv.RawSpecText,
                PricingMode = rv.PricingMode,
                DrawingWeight = rv.DrawingWeight,
                UnitPrice = rv.UnitPrice,
                TaxRate = rv.TaxRate,
                EffectiveFrom = rv.EffectiveFrom,
                EffectiveTo = rv.EffectiveTo,
                IsVoided = rv.IsVoided
            });
        }

        var batchUpdates = new List<(long ItemId, CalcStatus Status, PurchaseCalculation? Calculation)>(candidates.Count);
        int calculatedCount = 0;
        int overweightCount = 0;
        int missingMatCount = 0;
        int missingPriceCount = 0;
        int missingWeightCount = 0;
        int noValidPriceCount = 0;
        int conflictPriceCount = 0;
        int pricingModeMismatchCount = 0;
        int skippedLockedCount = 0;
        int partialMonthCount = 0;
        string calcTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

        foreach (PurchaseCalculationCandidate item in candidates)
        {
            ct.ThrowIfCancellationRequested();

            if (item.IsLocked)
            {
                skippedLockedCount++;
                continue;
            }

            // 保留人工裁决快照，除非用户显式要求覆盖
            if (filter.IncludeAlreadyCalculated
                && !filter.OverwriteManualResolutions
                && item.CurrentStatus == CalcStatus.Calculated
                && item.CurrentMatchSource == PriceMatchSource.Manual)
            {
                continue;
            }

            string normSpec = TextNormalizer.ResolveMaterialLookupKey(item.Spec, item.MaterialName);
            rulesByKey.TryGetValue((item.SupplierId, normSpec), out List<MaterialPriceRule>? candidateRules);

            PriceMatchResult match = PriceRuleMatcher.Match(
                candidateRules,
                item.RefDocNo,
                item.DocDate,
                item.DeliveryWeight,
                item.ItemPricingMode);

            if (match.IsPartialMonthCoverage)
            {
                partialMonthCount++;
            }

            if (match.Status == CalcStatus.Calculated && match.MatchedRule is not null)
            {
                MaterialPriceRule rule = match.MatchedRule;
                PricingMode effectivePricingMode = match.EffectivePricingMode ?? rule.PricingMode;
                PricingCalculationResult calc = PricingCalculator.Calculate(new PricingCalculationInput(
                    PricingMode: effectivePricingMode,
                    Quantity: item.Quantity,
                    DeliveryWeight: item.DeliveryWeight,
                    DrawingWeight: rule.DrawingWeight,
                    UnitPrice: rule.UnitPrice!.Value,
                    TaxRate: rule.TaxRate));

                if (calc.IsOverweightCapped)
                {
                    overweightCount++;
                }

                calculatedCount++;
                batchUpdates.Add((item.ItemId, CalcStatus.Calculated, new PurchaseCalculation
                {
                    PurchaseItemId = item.ItemId,
                    PriceRuleId = rule.Id,
                    PriceMatchSource = match.MatchSource,
                    PriceMatchKey = match.MatchKey,
                    AppliedPricingMode = calc.AppliedPricingMode,
                    AppliedDrawingWeight = calc.AppliedDrawingWeight,
                    BillableUnitWeight = calc.BillableUnitWeight,
                    UnitWeightDeviation = calc.UnitWeightDeviation,
                    IsOverweightCapped = calc.IsOverweightCapped,
                    AppliedUnitPrice = calc.AppliedUnitPrice,
                    ComputedUnitPriceExact = calc.ComputedUnitPriceExact,
                    AppliedTaxRate = calc.AppliedTaxRate,
                    NetAmount = calc.NetAmount,
                    TaxAmount = calc.TaxAmount,
                    GrossAmount = calc.GrossAmount,
                    CalculatedAt = calcTime
                }));
            }
            else
            {
                switch (match.Status)
                {
                    case CalcStatus.MissingMaterial: missingMatCount++; break;
                    case CalcStatus.MissingPrice: missingPriceCount++; break;
                    case CalcStatus.MissingWeight: missingWeightCount++; break;
                    case CalcStatus.NoValidPrice: noValidPriceCount++; break;
                    case CalcStatus.ConflictPrice: conflictPriceCount++; break;
                    case CalcStatus.PricingModeMismatch: pricingModeMismatchCount++; break;
                }

                batchUpdates.Add((item.ItemId, match.Status, null));
            }
        }

        await _purchaseRepository.SaveCalculationsBatchAsync(batchUpdates, ct);
        sw.Stop();

        int errorCount = missingMatCount + missingPriceCount + missingWeightCount + noValidPriceCount + conflictPriceCount + pricingModeMismatchCount;
        await _auditLogRepository.AppendAsync(
            "ACCOUNTING_RUN",
            filter.ImportBatchId?.ToString() ?? filter.SupplierId?.ToString() ?? "ALL",
            $"批量财务核算完成（耗时 {sw.ElapsedMilliseconds}ms）：评估 {candidates.Count} 行，成功 {calculatedCount} 行（超重封顶 {overweightCount} 行），异常 {errorCount} 行（其中计价模式不匹配 {pricingModeMismatchCount} 行），锁定跳过 {skippedLockedCount} 行。",
            ct);

        return new AccountingRunSummary(
            TotalEvaluated: candidates.Count,
            CalculatedCount: calculatedCount,
            OverweightCappedCount: overweightCount,
            MissingMaterialCount: missingMatCount,
            MissingPriceCount: missingPriceCount,
            MissingWeightCount: missingWeightCount,
            NoValidPriceCount: noValidPriceCount,
            ConflictPriceCount: conflictPriceCount,
            SkippedLockedCount: skippedLockedCount,
            PartialMonthWarningCount: partialMonthCount,
            ElapsedMilliseconds: sw.ElapsedMilliseconds,
            PricingModeMismatchCount: pricingModeMismatchCount);
    }

    public async Task<bool> UpdateDeliveryWeightAndRecalculateAsync(
        long itemId,
        decimal deliveryWeight,
        CancellationToken ct = default)
    {
        if (deliveryWeight < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(deliveryWeight), "送货重量不能为负数。");
        }

        decimal roundedWeight = FinanceMath.RoundMetric(deliveryWeight);
        bool updated = await _purchaseRepository.UpdateItemDeliveryWeightAsync(itemId, roundedWeight, ct);
        if (!updated)
        {
            return false;
        }

        await _auditLogRepository.AppendAsync(
            "UPDATE_WEIGHT",
            itemId.ToString(),
            $"补录明细 #{itemId} 送货重量为 {FinanceMath.FormatMetric(roundedWeight)} kg 并触发自动重算。",
            ct);

        await RunCalculationAsync(new AccountingRunFilter(IncludeAlreadyCalculated: false), ct);
        return true;
    }

    /// <summary>
    /// 批量导入送货重量补录表 (.xlsx)，原子更新未锁定明细并自动触发待核算项重算（P2-7）。
    /// </summary>
    public async Task<(int ParsedRows, int UpdatedItems, AccountingRunSummary CalcSummary, IReadOnlyList<string> Warnings)>
        BatchImportDeliveryWeightsAsync(string filePath, CancellationToken ct = default)
    {
        (IReadOnlyList<ParsedWeightPatchRow> rows, IReadOnlyList<string> warnings) =
            await _weightBatchParser.ParseAsync(filePath, ct);

        int updated = await _purchaseRepository.BatchUpdateDeliveryWeightsByKeyAsync(
            rows.Select(r => (r.BusinessKey, r.DeliveryWeight)).ToList(), ct);

        await _auditLogRepository.AppendAsync(
            "BATCH_UPDATE_WEIGHT",
            Path.GetFileName(filePath),
            $"批量补录送货重量 {Path.GetFileName(filePath)}：解析 {rows.Count} 行，更新未锁定明细 {updated} 行。",
            ct);

        if (updated == 0)
        {
            return (rows.Count, 0, new AccountingRunSummary(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), warnings);
        }

        AccountingRunSummary summary = await RunCalculationAsync(new AccountingRunFilter(IncludeAlreadyCalculated: false), ct);
        return (rows.Count, updated, summary, warnings);
    }

    public async Task<bool> UpdateVoucherInvoiceNoAsync(long voucherId, string? invoiceNo, CancellationToken ct = default)
    {
        bool ok = await _purchaseRepository.UpdateVoucherInvoiceNoAsync(voucherId, invoiceNo, ct);
        if (ok)
        {
            await _auditLogRepository.AppendAsync("UPDATE_INVOICE", voucherId.ToString(), $"更新单据 #{voucherId} 发票号为：{invoiceNo}", ct);
        }

        return ok;
    }

    /// <summary>
    /// 获取月内多价冲突明细 (ConflictPrice) 在对应周期内命中的全部候选价格规则（P1-8）。
    /// </summary>
    public async Task<IReadOnlyList<MaterialPriceRuleView>> GetCandidateRulesForItemAsync(
        long purchaseItemId,
        CancellationToken ct = default)
    {
        PurchaseCalculationCandidate item = await _purchaseRepository.GetCalculationCandidateByIdAsync(purchaseItemId, ct)
            ?? throw new InvalidOperationException($"找不到采购明细 #{purchaseItemId}。");

        string lookupKey = TextNormalizer.ResolveMaterialLookupKey(item.Spec, item.MaterialName);
        IReadOnlyList<MaterialPriceRuleView> allForSup =
            await _materialRepository.QueryPriceRuleViewsAsync(item.SupplierId, includeVoided: false, ct: ct);

        DateOnly windowStart;
        DateOnly windowEnd;
        if (RefDocMonthExtractor.TryExtract(item.RefDocNo, out YearMonth ym))
        {
            windowStart = ym.StartDate;
            windowEnd = ym.EndDate;
        }
        else
        {
            windowStart = item.DocDate;
            windowEnd = item.DocDate;
        }

        return allForSup
            .Where(r => string.Equals(TextNormalizer.NormalizeKeySegment(r.SpecCode), lookupKey, StringComparison.Ordinal)
                        && r.EffectiveFrom <= windowEnd
                        && r.EffectiveTo >= windowStart)
            .OrderBy(r => r.EffectiveFrom)
            .ToList();
    }

    /// <summary>
    /// 人工裁决月内多价冲突：使用指定价格规则强制核算并记录 PriceMatchSource.Manual 快照（P1-8）。
    /// </summary>
    public async Task<PricingCalculationResult> ApplyManualPriceRuleAsync(
        long purchaseItemId,
        long priceRuleId,
        CancellationToken ct = default)
    {
        PurchaseCalculationCandidate item = await _purchaseRepository.GetCalculationCandidateByIdAsync(purchaseItemId, ct)
            ?? throw new InvalidOperationException($"找不到采购明细 #{purchaseItemId}。");

        if (item.IsLocked)
        {
            throw new InvalidOperationException("该明细已核销锁定，禁止人工重算。");
        }

        IReadOnlyList<MaterialPriceRuleView> rules = await _materialRepository.QueryPriceRuleViewsAsync(item.SupplierId, includeVoided: false, ct: ct);
        MaterialPriceRuleView rule = rules.FirstOrDefault(r => r.RuleId == priceRuleId)
            ?? throw new InvalidOperationException($"找不到指定的有效价格规则 #{priceRuleId}。");

        string lookupKey = TextNormalizer.ResolveMaterialLookupKey(item.Spec, item.MaterialName);
        if (!string.Equals(TextNormalizer.NormalizeKeySegment(rule.SpecCode), lookupKey, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"所选价格规则 #{priceRuleId}（物料键 {rule.SpecCode}）与当前明细物料（{lookupKey}）不匹配，禁止跨物料裁决。");
        }

        if (!rule.UnitPrice.HasValue)
        {
            throw new InvalidOperationException($"价格规则 #{priceRuleId} 尚未填写批准单价。");
        }

        PricingMode effectiveMode = item.ItemPricingMode ?? rule.PricingMode;
        if (item.ItemPricingMode.HasValue && item.ItemPricingMode.Value != rule.PricingMode)
        {
            throw new InvalidOperationException($"计价模式不匹配：明细为「{item.ItemPricingMode.Value.ToDisplayText()}」，但所选价格规则 #{priceRuleId} 为「{rule.PricingMode.ToDisplayText()}」，请核对后再裁决。");
        }

        if (effectiveMode == PricingMode.WeightCappedKg)
        {
            if (!item.DeliveryWeight.HasValue || item.DeliveryWeight.Value <= 0m)
            {
                throw new InvalidOperationException("公斤封顶物料缺少大于 0 的送货重量，请先补录送货重量。");
            }

            if (FinanceMath.RoundMetric(rule.DrawingWeight) <= 0m)
            {
                throw new InvalidOperationException("公斤封顶物料对应的价格规则缺少有效图纸重量（需大于 0）。");
            }
        }

        PricingCalculationResult calc = PricingCalculator.Calculate(new PricingCalculationInput(
            effectiveMode, item.Quantity, item.DeliveryWeight, rule.DrawingWeight, rule.UnitPrice.Value, rule.TaxRate));

        string matchKey = RefDocMonthExtractor.TryExtract(item.RefDocNo, out YearMonth ym)
            ? ym.ToIsoString()
            : item.DocDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        int saved = await _purchaseRepository.SaveCalculationsBatchAsync(
        [
            (purchaseItemId, CalcStatus.Calculated, new PurchaseCalculation
            {
                PurchaseItemId = purchaseItemId,
                PriceRuleId = rule.RuleId,
                PriceMatchSource = PriceMatchSource.Manual,
                PriceMatchKey = matchKey,
                AppliedPricingMode = calc.AppliedPricingMode,
                AppliedDrawingWeight = calc.AppliedDrawingWeight,
                BillableUnitWeight = calc.BillableUnitWeight,
                UnitWeightDeviation = calc.UnitWeightDeviation,
                IsOverweightCapped = calc.IsOverweightCapped,
                AppliedUnitPrice = calc.AppliedUnitPrice,
                ComputedUnitPriceExact = calc.ComputedUnitPriceExact,
                AppliedTaxRate = calc.AppliedTaxRate,
                NetAmount = calc.NetAmount,
                TaxAmount = calc.TaxAmount,
                GrossAmount = calc.GrossAmount,
                CalculatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
            })
        ], ct);

        if (saved == 0)
        {
            throw new InvalidOperationException("该明细可能已被并发核销锁定，未能写入人工裁决结果。");
        }

        await _auditLogRepository.AppendAsync(
            "MANUAL_PRICE_RESOLVE",
            $"Item#{purchaseItemId}",
            $"人工裁决明细 #{purchaseItemId}（{item.DocNo}/{item.Spec}）适用价格规则 #{priceRuleId}（区间 {rule.EffectiveFrom:yyyy-MM-dd}~{rule.EffectiveTo:yyyy-MM-dd}，单价 {FinanceMath.FormatMetric(rule.UnitPrice.Value)}），价税合计 ¥{FinanceMath.FormatAmount2(calc.GrossAmount)}",
            ct);

        return calc;
    }

    public Task<IReadOnlyList<PurchaseDetailView>> QueryDetailsAsync(PurchaseQueryFilter filter, CancellationToken ct = default) =>
        _purchaseRepository.QueryDetailsAsync(filter, ct);

    public Task<PurchaseTotalsSummary> QueryTotalsAsync(PurchaseQueryFilter filter, CancellationToken ct = default) =>
        _purchaseRepository.QueryTotalsAsync(filter, ct);

    public async Task<(int VoucherCount, int ItemCount)> ExportCalculatedFormatAAsync(
        string outputPath,
        PurchaseQueryFilter filter,
        CancellationToken ct = default)
    {
        IReadOnlyList<FormatAVoucherBlock> vouchers =
            await _purchaseRepository.QueryVouchersForFormatAAsync(filter, ct);

        if (vouchers.Count == 0)
        {
            throw new InvalidOperationException("当前筛选条件下没有可导出的核算单据。");
        }

        await _formatACodec.ExportAsync(outputPath, vouchers, ct);
        int itemCount = vouchers.Sum(v => v.Items.Count);
        await _auditLogRepository.AppendAsync(
            "EXPORT_ACCOUNTING_FORMAT_A",
            Path.GetFileName(outputPath),
            $"导出财务核算标准采购开单 {vouchers.Count} 张（{itemCount} 行）",
            ct);

        return (vouchers.Count, itemCount);
    }

    public async Task<int> ExportAccountingFlatSummaryAsync(
        string outputPath,
        PurchaseQueryFilter filter,
        CancellationToken ct = default)
    {
        PurchaseQueryFilter unbounded = filter with { Limit = int.MaxValue, Offset = 0 };
        IReadOnlyList<PurchaseDetailView> details = await _purchaseRepository.QueryDetailsAsync(unbounded, ct);
        if (details.Count == 0)
        {
            throw new InvalidOperationException("当前筛选条件下没有可导出的财务核算明细。");
        }

        PurchaseTotalsSummary totals = await _purchaseRepository.QueryTotalsAsync(unbounded, ct);
        await _flatExporter.ExportAsync(outputPath, details, totals, ct);
        await _auditLogRepository.AppendAsync(
            "EXPORT_ACCOUNTING_FLAT",
            Path.GetFileName(outputPath),
            $"导出财务核算平铺汇总表 {details.Count} 行（价税合计 ¥{FinanceMath.FormatAmount2(totals.TotalGrossAmount)}）",
            ct);

        return details.Count;
    }
}
