namespace FinTally.Domain.Engines;

public sealed record PriceRangeEntry(
    string SourceTag,
    string GroupKey,
    string SupplierDisplay,
    string SpecDisplay,
    DateOnly EffectiveFrom,
    DateOnly EffectiveTo,
    bool IsVoided);

public sealed record DateRangeConflict(
    string GroupKey,
    string SupplierDisplay,
    string SpecDisplay,
    string FirstSourceTag,
    string SecondSourceTag,
    DateOnly OverlapFrom,
    DateOnly OverlapTo,
    string Message);

public sealed record DateRangeGapWarning(
    string GroupKey,
    string SupplierDisplay,
    string SpecDisplay,
    DateOnly GapFrom,
    DateOnly GapTo,
    string Message);

public sealed record DateRangeCheckReport(
    IReadOnlyList<DateRangeConflict> Conflicts,
    IReadOnlyList<DateRangeGapWarning> GapWarnings)
{
    public bool HasConflicts => Conflicts.Count > 0;
}

/// <summary>
/// 扫描线算法 O(N log N) 检测同「供应商 + 规格型号」下价格有效区间的重叠冲突与时间断档。
/// </summary>
public static class DateRangeOverlapChecker
{
    public static DateRangeCheckReport Check(IEnumerable<PriceRangeEntry> entries)
    {
        var conflicts = new List<DateRangeConflict>();
        var gaps = new List<DateRangeGapWarning>();

        var activeGroups = entries
            .Where(e => !e.IsVoided)
            .GroupBy(e => e.GroupKey, StringComparer.Ordinal);

        foreach (IGrouping<string, PriceRangeEntry> group in activeGroups)
        {
            var sorted = new List<PriceRangeEntry>();
            foreach (PriceRangeEntry item in group)
            {
                if (item.EffectiveFrom > item.EffectiveTo)
                {
                    conflicts.Add(new DateRangeConflict(
                        item.GroupKey,
                        item.SupplierDisplay,
                        item.SpecDisplay,
                        item.SourceTag,
                        item.SourceTag,
                        item.EffectiveFrom,
                        item.EffectiveTo,
                        $"[{item.SourceTag}] 起始日期 ({item.EffectiveFrom:yyyy-MM-dd}) 晚于终止日期 ({item.EffectiveTo:yyyy-MM-dd})。"));
                    continue;
                }

                sorted.Add(item);
            }

            if (sorted.Count <= 1)
            {
                continue;
            }

            sorted.Sort((a, b) =>
            {
                int cmp = a.EffectiveFrom.CompareTo(b.EffectiveFrom);
                return cmp != 0 ? cmp : a.EffectiveTo.CompareTo(b.EffectiveTo);
            });

            PriceRangeEntry prev = sorted[0];
            for (int i = 1; i < sorted.Count; i++)
            {
                PriceRangeEntry curr = sorted[i];
                if (prev.EffectiveTo >= curr.EffectiveFrom)
                {
                    DateOnly overlapEnd = prev.EffectiveTo < curr.EffectiveTo ? prev.EffectiveTo : curr.EffectiveTo;
                    conflicts.Add(new DateRangeConflict(
                        curr.GroupKey,
                        curr.SupplierDisplay,
                        curr.SpecDisplay,
                        prev.SourceTag,
                        curr.SourceTag,
                        curr.EffectiveFrom,
                        overlapEnd,
                        $"[{prev.SourceTag}] ({prev.EffectiveFrom:yyyy-MM-dd}~{prev.EffectiveTo:yyyy-MM-dd}) 与 [{curr.SourceTag}] ({curr.EffectiveFrom:yyyy-MM-dd}~{curr.EffectiveTo:yyyy-MM-dd}) 存在日期重叠。"));

                    // 保持最远覆盖边界，避免漏检后续短区间冲突
                    if (curr.EffectiveTo > prev.EffectiveTo)
                    {
                        prev = curr;
                    }
                }
                else
                {
                    DateOnly expectedNext = prev.EffectiveTo.AddDays(1);
                    if (expectedNext < curr.EffectiveFrom)
                    {
                        gaps.Add(new DateRangeGapWarning(
                            curr.GroupKey,
                            curr.SupplierDisplay,
                            curr.SpecDisplay,
                            expectedNext,
                            curr.EffectiveFrom.AddDays(-1),
                            $"价格区间在 {expectedNext:yyyy-MM-dd} ~ {curr.EffectiveFrom.AddDays(-1):yyyy-MM-dd} 存在断档。"));
                    }

                    prev = curr;
                }
            }
        }

        return new DateRangeCheckReport(conflicts, gaps);
    }
}
