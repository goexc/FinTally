using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Domain.Engines;

public sealed record ReconcileInternalRow(
    long PurchaseItemId,
    string DocNo,
    DateOnly DocDate,
    string RefDocNo,
    string MaterialName,
    string Spec,
    string BusinessKey,
    decimal Quantity,
    decimal? DeliveryWeight,
    decimal? DrawingWeight,
    decimal? UnitWeightDeviation,
    decimal? UnitPrice,
    decimal? NetAmount,
    decimal? TaxAmount,
    decimal? GrossAmount,
    decimal? TaxRate = null);

public sealed record ReconcileSupplierRow(
    int SourceRowNo,
    string? DocNo,
    DateOnly? DocDate,
    string? InvoiceNo,
    string? RefDocNo,
    string MaterialName,
    string Spec,
    decimal Quantity,
    decimal? DeliveryWeight,
    decimal? DrawingWeight,
    decimal? UnitWeightDeviation,
    decimal? UnitPrice,
    decimal? NetAmount,
    decimal? TaxAmount,
    decimal? GrossAmount,
    decimal? TaxRate = null);

public sealed record ReconcileLineResult(
    ReconcileMatchType MatchType,
    ReconcileMatchStatus MatchStatus,
    ReconcileInternalRow? InternalRow,
    ReconcileSupplierRow? SupplierRow,
    string BusinessKey,
    string DocNo,
    string RefDocNo,
    string MaterialName,
    string Spec,
    decimal? DiffGross,
    string DiffSummary);

public sealed record ReconcileSpecSummary(
    string SpecKey,
    string SpecDisplay,
    string MaterialName,
    int InternalLineCount,
    int SupplierLineCount,
    decimal InternalTotalQty,
    decimal SupplierTotalQty,
    decimal DiffQty,
    decimal InternalTotalGross,
    decimal SupplierTotalGross,
    decimal DiffGross,
    int DiscrepancyLineCount);

public sealed record ReconciliationResult(
    IReadOnlyList<ReconcileLineResult> Lines,
    IReadOnlyList<ReconcileSpecSummary> SpecSummaries,
    int InternalCount,
    int SupplierCount,
    int MatchedCount,
    int ToleranceMatchedCount,
    int DiscrepancyCount,
    decimal InternalGrossTotal,
    decimal SupplierGrossTotal,
    decimal DiffGrossTotal);

/// <summary>
/// 供应商标准采购开单（原格式 A）对账核心引擎。
/// 支持精确键 (单号+引用单号+货品名称+规格) 逐行 HashJoin、缺单号降级匹配、
/// 零容差/可选尾差容忍（如 ±0.01 元）以及按规格(图号)汇总双视图。
/// </summary>
public static class ReconciliationEngine
{
    public static ReconciliationResult Reconcile(
        IReadOnlyList<ReconcileInternalRow> internalRows,
        IReadOnlyList<ReconcileSupplierRow> supplierRows,
        decimal toleranceAmount = 0m)
    {
        if (toleranceAmount < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(toleranceAmount), "金额容差不能为负数。");
        }

        var lines = new List<ReconcileLineResult>(Math.Max(internalRows.Count, supplierRows.Count));

        // 1. 建立我方精确键索引与降级键队列
        var internalByExactKey = new Dictionary<string, ReconcileInternalRow>(StringComparer.Ordinal);
        var internalByRefFallback = new Dictionary<string, Queue<ReconcileInternalRow>>(StringComparer.Ordinal);
        var internalByDateFallback = new Dictionary<string, Queue<ReconcileInternalRow>>(StringComparer.Ordinal);
        var matchedInternalIds = new HashSet<long>();

        foreach (ReconcileInternalRow row in internalRows)
        {
            internalByExactKey[row.BusinessKey] = row;

            if (!string.IsNullOrWhiteSpace(row.RefDocNo))
            {
                string refKey = BuildRefFallbackKey(row.RefDocNo, row.MaterialName, row.Spec);
                Enqueue(internalByRefFallback, refKey, row);
            }

            string dateKey = BuildDateFallbackKey(row.DocDate, row.MaterialName, row.Spec, row.DeliveryWeight);
            Enqueue(internalByDateFallback, dateKey, row);
        }

        // 2. 扫描供应商行：检测供应商文件内部重复并执行精确匹配，未匹配且缺键的暂存进入降级匹配
        var seenSupplierKeys = new HashSet<string>(StringComparer.Ordinal);
        var pendingFallback = new List<ReconcileSupplierRow>();

        foreach (ReconcileSupplierRow sup in supplierRows)
        {
            bool hasFullExactKey = !string.IsNullOrWhiteSpace(sup.DocNo) && !string.IsNullOrWhiteSpace(sup.RefDocNo);
            if (hasFullExactKey)
            {
                string exactKey = TextNormalizer.BuildPurchaseBusinessKey(
                    sup.DocNo!, sup.RefDocNo, sup.MaterialName, sup.Spec);

                if (!seenSupplierKeys.Add(exactKey))
                {
                    lines.Add(new ReconcileLineResult(
                        ReconcileMatchType.Unmatched,
                        ReconcileMatchStatus.DuplicateInFile,
                        null,
                        sup,
                        exactKey,
                        sup.DocNo ?? string.Empty,
                        sup.RefDocNo ?? string.Empty,
                        sup.MaterialName,
                        sup.Spec,
                        sup.GrossAmount,
                        $"供应商文件第 {sup.SourceRowNo} 行存在重复业务键（单号+引用单号+货品+规格）。"));
                    continue;
                }

                if (internalByExactKey.TryGetValue(exactKey, out ReconcileInternalRow? internalRow)
                    && matchedInternalIds.Add(internalRow.PurchaseItemId))
                {
                    lines.Add(CompareMatchedPair(ReconcileMatchType.ExactKey, internalRow, sup, toleranceAmount));
                }
                else
                {
                    lines.Add(new ReconcileLineResult(
                        ReconcileMatchType.Unmatched,
                        ReconcileMatchStatus.SupplierOnly,
                        null,
                        sup,
                        exactKey,
                        sup.DocNo ?? string.Empty,
                        sup.RefDocNo ?? string.Empty,
                        sup.MaterialName,
                        sup.Spec,
                        sup.GrossAmount,
                        "供应商多出（我方选定对账范围内无此单据明细）。"));
                }
            }
            else
            {
                pendingFallback.Add(sup);
            }
        }

        // 3. 降级匹配（仅针对供应商未提供完整单号/引用单号的行）
        foreach (ReconcileSupplierRow sup in pendingFallback)
        {
            ReconcileInternalRow? candidate = null;

            if (!string.IsNullOrWhiteSpace(sup.RefDocNo))
            {
                string refKey = BuildRefFallbackKey(sup.RefDocNo!, sup.MaterialName, sup.Spec);
                candidate = DequeueUnmatched(internalByRefFallback, refKey, matchedInternalIds);
            }

            if (candidate is null && sup.DocDate.HasValue)
            {
                string dateKey = BuildDateFallbackKey(sup.DocDate.Value, sup.MaterialName, sup.Spec, sup.DeliveryWeight);
                candidate = DequeueUnmatched(internalByDateFallback, dateKey, matchedInternalIds);
            }

            if (candidate is not null && matchedInternalIds.Add(candidate.PurchaseItemId))
            {
                lines.Add(CompareMatchedPair(ReconcileMatchType.FallbackKey, candidate, sup, toleranceAmount));
            }
            else
            {
                string fallbackBizKey = TextNormalizer.BuildPurchaseBusinessKey(
                    sup.DocNo ?? string.Empty, sup.RefDocNo, sup.MaterialName, sup.Spec);
                lines.Add(new ReconcileLineResult(
                    ReconcileMatchType.Unmatched,
                    ReconcileMatchStatus.SupplierOnly,
                    null,
                    sup,
                    fallbackBizKey,
                    sup.DocNo ?? string.Empty,
                    sup.RefDocNo ?? string.Empty,
                    sup.MaterialName,
                    sup.Spec,
                    sup.GrossAmount,
                    "供应商多出（降级匹配亦未在我方找到对应明细）。"));
            }
        }

        // 4. 收集我方多出（供应商漏报）记录
        foreach (ReconcileInternalRow row in internalRows)
        {
            if (!matchedInternalIds.Contains(row.PurchaseItemId))
            {
                lines.Add(new ReconcileLineResult(
                    ReconcileMatchType.Unmatched,
                    ReconcileMatchStatus.InternalOnly,
                    row,
                    null,
                    row.BusinessKey,
                    row.DocNo,
                    row.RefDocNo,
                    row.MaterialName,
                    row.Spec,
                    row.GrossAmount.HasValue ? -row.GrossAmount.Value : null,
                    "我方多出（供应商交货明细中未包含此记录）。"));
            }
        }

        // 5. 生成按规格(图纸编号)汇总视图
        IReadOnlyList<ReconcileSpecSummary> summaries = BuildSpecSummaries(lines);

        int matchedCount = lines.Count(l => l.MatchStatus == ReconcileMatchStatus.Matched);
        int toleranceCount = lines.Count(l => l.MatchStatus == ReconcileMatchStatus.MatchedTolerance);
        int discrepancyCount = lines.Count - matchedCount - toleranceCount;

        decimal internalGrossTotal = FinanceMath.RoundAmount(internalRows.Sum(r => r.GrossAmount ?? 0m));
        decimal supplierGrossTotal = FinanceMath.RoundAmount(supplierRows.Sum(r => r.GrossAmount ?? 0m));
        decimal diffGrossTotal = FinanceMath.RoundAmount(supplierGrossTotal - internalGrossTotal);

        return new ReconciliationResult(
            Lines: lines,
            SpecSummaries: summaries,
            InternalCount: internalRows.Count,
            SupplierCount: supplierRows.Count,
            MatchedCount: matchedCount,
            ToleranceMatchedCount: toleranceCount,
            DiscrepancyCount: discrepancyCount,
            InternalGrossTotal: internalGrossTotal,
            SupplierGrossTotal: supplierGrossTotal,
            DiffGrossTotal: diffGrossTotal);
    }

    private static ReconcileLineResult CompareMatchedPair(
        ReconcileMatchType matchType,
        ReconcileInternalRow internalRow,
        ReconcileSupplierRow supplierRow,
        decimal toleranceAmount)
    {
        var diffs = new List<string>();
        ReconcileMatchStatus? primaryDiffStatus = null;

        if (matchType == ReconcileMatchType.FallbackKey)
        {
            diffs.Add("[降级匹配需复核]");
        }

        if (internalRow.Quantity != supplierRow.Quantity)
        {
            primaryDiffStatus ??= ReconcileMatchStatus.QtyDiff;
            decimal diffQty = supplierRow.Quantity - internalRow.Quantity;
            diffs.Add($"数量不符(我方 {FinanceMath.FormatExact(internalRow.Quantity)} vs 供应商 {FinanceMath.FormatExact(supplierRow.Quantity)}, 差 {diffQty:+#.######;-#.######;0})");
        }

        if (supplierRow.DeliveryWeight.HasValue && internalRow.DeliveryWeight.HasValue
            && internalRow.DeliveryWeight.Value != supplierRow.DeliveryWeight.Value)
        {
            primaryDiffStatus ??= ReconcileMatchStatus.WeightDiff;
            diffs.Add($"送货重量不符(我方 {FinanceMath.FormatExact(internalRow.DeliveryWeight.Value)} vs 供应商 {FinanceMath.FormatExact(supplierRow.DeliveryWeight.Value)})");
        }
        else if (supplierRow.DeliveryWeight.HasValue && !internalRow.DeliveryWeight.HasValue)
        {
            primaryDiffStatus ??= ReconcileMatchStatus.WeightDiff;
            diffs.Add($"我方缺失送货重量(供应商 {FinanceMath.FormatExact(supplierRow.DeliveryWeight.Value)})");
        }
        else if (!supplierRow.DeliveryWeight.HasValue && internalRow.DeliveryWeight.HasValue
                 && internalRow.DrawingWeight is > 0m)
        {
            primaryDiffStatus ??= ReconcileMatchStatus.WeightDiff;
            diffs.Add($"供应商缺失送货重量(我方 {FinanceMath.FormatExact(internalRow.DeliveryWeight.Value)})");
        }

        if (supplierRow.DrawingWeight.HasValue && internalRow.DrawingWeight.HasValue
            && internalRow.DrawingWeight.Value != supplierRow.DrawingWeight.Value)
        {
            primaryDiffStatus ??= ReconcileMatchStatus.DeviationDiff;
            diffs.Add($"图纸重量不符(我方 {FinanceMath.FormatExact(internalRow.DrawingWeight.Value)} vs 供应商 {FinanceMath.FormatExact(supplierRow.DrawingWeight.Value)})");
        }

        if (supplierRow.UnitWeightDeviation.HasValue && internalRow.UnitWeightDeviation.HasValue
            && internalRow.UnitWeightDeviation.Value != supplierRow.UnitWeightDeviation.Value)
        {
            primaryDiffStatus ??= ReconcileMatchStatus.DeviationDiff;
            diffs.Add($"偏差重量不符(我方 {FinanceMath.FormatExact(internalRow.UnitWeightDeviation.Value)} vs 供应商 {FinanceMath.FormatExact(supplierRow.UnitWeightDeviation.Value)})");
        }

        // 含税单价核对（若双方均有值，保留 6 位小数口径校验）
        if (supplierRow.UnitPrice.HasValue && internalRow.UnitPrice.HasValue)
        {
            decimal diffUnitPrice = FinanceMath.RoundMetric(supplierRow.UnitPrice.Value - internalRow.UnitPrice.Value);
            if (Math.Abs(diffUnitPrice) > 0.0001m)
            {
                primaryDiffStatus ??= ReconcileMatchStatus.PriceOrAmountDiff;
                diffs.Add($"含税单价不符(我方 {FinanceMath.FormatExact(internalRow.UnitPrice.Value)} vs 供应商 {FinanceMath.FormatExact(supplierRow.UnitPrice.Value)})");
            }
        }

        // 税率核对（15 列标准采购开单必填税率列，发现不一致或缺失时在差异说明中显式标注）
        if (supplierRow.TaxRate.HasValue && internalRow.TaxRate.HasValue)
        {
            decimal diffTaxRate = FinanceMath.RoundMetric(supplierRow.TaxRate.Value - internalRow.TaxRate.Value);
            if (diffTaxRate != 0m)
            {
                primaryDiffStatus ??= ReconcileMatchStatus.PriceOrAmountDiff;
                diffs.Add($"税率不符(我方 {FormatTaxRate(internalRow.TaxRate.Value)} vs 供应商 {FormatTaxRate(supplierRow.TaxRate.Value)})");
            }
        }
        else if (!supplierRow.TaxRate.HasValue && internalRow.TaxRate.HasValue)
        {
            primaryDiffStatus ??= ReconcileMatchStatus.PriceOrAmountDiff;
            diffs.Add($"供应商缺失税率(我方 {FormatTaxRate(internalRow.TaxRate.Value)})");
        }
        else if (supplierRow.TaxRate.HasValue && !internalRow.TaxRate.HasValue)
        {
            primaryDiffStatus ??= ReconcileMatchStatus.PriceOrAmountDiff;
            diffs.Add($"我方缺失税率(供应商 {FormatTaxRate(supplierRow.TaxRate.Value)})");
        }

        // 独立校验价税合计、非税金额与税额三项（绝不因价税合计在容差内而跳过非税/税额，防止税率错误漏检！）
        decimal? diffGross = null;
        bool hasAnyToleranceDiff = false;

        if (supplierRow.GrossAmount.HasValue && internalRow.GrossAmount.HasValue)
        {
            diffGross = FinanceMath.RoundAmount(supplierRow.GrossAmount.Value - internalRow.GrossAmount.Value);
            if (diffGross.Value != 0m)
            {
                if (Math.Abs(diffGross.Value) <= toleranceAmount)
                {
                    hasAnyToleranceDiff = true;
                    diffs.Add($"价税合计尾差 {FinanceMath.FormatAmount4(diffGross.Value)} 在容差 ±{FinanceMath.FormatAmount4(toleranceAmount)} 内");
                }
                else
                {
                    primaryDiffStatus ??= ReconcileMatchStatus.PriceOrAmountDiff;
                    diffs.Add($"价税合计不符(我方 {FinanceMath.FormatAmount4(internalRow.GrossAmount.Value)} vs 供应商 {FinanceMath.FormatAmount4(supplierRow.GrossAmount.Value)}, 差 {FinanceMath.FormatAmount4(diffGross.Value)})");
                }
            }
        }
        else if (supplierRow.GrossAmount.HasValue && !internalRow.GrossAmount.HasValue)
        {
            primaryDiffStatus ??= ReconcileMatchStatus.PriceOrAmountDiff;
            diffGross = supplierRow.GrossAmount.Value;
            diffs.Add("我方尚未核算金额，供应商已填写价税合计");
        }

        if (supplierRow.NetAmount.HasValue && internalRow.NetAmount.HasValue)
        {
            decimal diffNet = FinanceMath.RoundAmount(supplierRow.NetAmount.Value - internalRow.NetAmount.Value);
            if (diffNet != 0m)
            {
                if (Math.Abs(diffNet) <= toleranceAmount)
                {
                    hasAnyToleranceDiff = true;
                    diffs.Add($"非税金额尾差 {FinanceMath.FormatAmount4(diffNet)} 在容差内");
                }
                else
                {
                    primaryDiffStatus ??= ReconcileMatchStatus.PriceOrAmountDiff;
                    diffs.Add($"非税金额不符(我方 {FinanceMath.FormatAmount4(internalRow.NetAmount.Value)} vs 供应商 {FinanceMath.FormatAmount4(supplierRow.NetAmount.Value)}, 差 {FinanceMath.FormatAmount4(diffNet)})");
                }
            }
        }

        if (supplierRow.TaxAmount.HasValue && internalRow.TaxAmount.HasValue)
        {
            decimal diffTax = FinanceMath.RoundAmount(supplierRow.TaxAmount.Value - internalRow.TaxAmount.Value);
            if (diffTax != 0m)
            {
                if (Math.Abs(diffTax) <= toleranceAmount)
                {
                    hasAnyToleranceDiff = true;
                    diffs.Add($"税额尾差 {FinanceMath.FormatAmount4(diffTax)} 在容差内");
                }
                else
                {
                    primaryDiffStatus ??= ReconcileMatchStatus.PriceOrAmountDiff;
                    diffs.Add($"税额不符(我方 {FinanceMath.FormatAmount4(internalRow.TaxAmount.Value)} vs 供应商 {FinanceMath.FormatAmount4(supplierRow.TaxAmount.Value)}, 差 {FinanceMath.FormatAmount4(diffTax)})");
                }
            }
        }

        ReconcileMatchStatus finalStatus = primaryDiffStatus
            ?? (hasAnyToleranceDiff ? ReconcileMatchStatus.MatchedTolerance : ReconcileMatchStatus.Matched);

        string summary = diffs.Count == 0 ? "完全一致" : string.Join("；", diffs);

        return new ReconcileLineResult(
            MatchType: matchType,
            MatchStatus: finalStatus,
            InternalRow: internalRow,
            SupplierRow: supplierRow,
            BusinessKey: internalRow.BusinessKey,
            DocNo: internalRow.DocNo,
            RefDocNo: internalRow.RefDocNo,
            MaterialName: internalRow.MaterialName,
            Spec: internalRow.Spec,
            DiffGross: diffGross,
            DiffSummary: summary);
    }

    private static string FormatTaxRate(decimal rate) => $"{FinanceMath.FormatExact(rate * 100m)}%";

    private static IReadOnlyList<ReconcileSpecSummary> BuildSpecSummaries(IReadOnlyList<ReconcileLineResult> lines)
    {
        return lines
            .GroupBy(l =>
            {
                string specKey = TextNormalizer.NormalizeKeySegment(l.Spec);
                return string.IsNullOrEmpty(specKey)
                    ? $"NAME:{TextNormalizer.NormalizeKeySegment(l.MaterialName)}"
                    : specKey;
            }, StringComparer.Ordinal)
            .Select(g =>
            {
                ReconcileLineResult first = g.First();
                decimal internalQty = g.Sum(x => x.InternalRow?.Quantity ?? 0m);
                decimal supplierQty = g.Sum(x => x.SupplierRow?.Quantity ?? 0m);
                decimal internalGross = FinanceMath.RoundAmount(g.Sum(x => x.InternalRow?.GrossAmount ?? 0m));
                decimal supplierGross = FinanceMath.RoundAmount(g.Sum(x => x.SupplierRow?.GrossAmount ?? 0m));
                int discrepancyLines = g.Count(x =>
                    x.MatchStatus is not (ReconcileMatchStatus.Matched or ReconcileMatchStatus.MatchedTolerance));

                return new ReconcileSpecSummary(
                    SpecKey: g.Key,
                    SpecDisplay: string.IsNullOrWhiteSpace(first.Spec) ? "(无规格)" : first.Spec,
                    MaterialName: first.MaterialName,
                    InternalLineCount: g.Count(x => x.InternalRow is not null),
                    SupplierLineCount: g.Count(x => x.SupplierRow is not null),
                    InternalTotalQty: internalQty,
                    SupplierTotalQty: supplierQty,
                    DiffQty: supplierQty - internalQty,
                    InternalTotalGross: internalGross,
                    SupplierTotalGross: supplierGross,
                    DiffGross: FinanceMath.RoundAmount(supplierGross - internalGross),
                    DiscrepancyLineCount: discrepancyLines);
            })
            .OrderByDescending(s => s.DiscrepancyLineCount > 0)
            .ThenBy(s => s.SpecDisplay, StringComparer.Ordinal)
            .ToList();
    }

    private static string BuildRefFallbackKey(string refDocNo, string materialName, string spec) =>
        $"{TextNormalizer.NormalizeKeySegment(refDocNo)}|{TextNormalizer.NormalizeKeySegment(materialName)}|{TextNormalizer.NormalizeKeySegment(spec)}";

    private static string BuildDateFallbackKey(DateOnly docDate, string materialName, string spec, decimal? weight) =>
        $"{docDate:yyyy-MM-dd}|{TextNormalizer.NormalizeKeySegment(materialName)}|{TextNormalizer.NormalizeKeySegment(spec)}|{FinanceMath.ToScaled6Nullable(weight)?.ToString() ?? "NULL"}";

    private static void Enqueue(
        Dictionary<string, Queue<ReconcileInternalRow>> map,
        string key,
        ReconcileInternalRow row)
    {
        if (!map.TryGetValue(key, out Queue<ReconcileInternalRow>? queue))
        {
            queue = new Queue<ReconcileInternalRow>();
            map[key] = queue;
        }

        queue.Enqueue(row);
    }

    private static ReconcileInternalRow? DequeueUnmatched(
        Dictionary<string, Queue<ReconcileInternalRow>> map,
        string key,
        HashSet<long> matchedIds)
    {
        if (!map.TryGetValue(key, out Queue<ReconcileInternalRow>? queue))
        {
            return null;
        }

        while (queue.Count > 0)
        {
            ReconcileInternalRow candidate = queue.Dequeue();
            if (!matchedIds.Contains(candidate.PurchaseItemId))
            {
                return candidate;
            }
        }

        return null;
    }
}
