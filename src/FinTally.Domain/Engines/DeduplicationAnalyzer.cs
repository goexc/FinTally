using FinTally.Domain.Enums;

namespace FinTally.Domain.Engines;

public sealed record IncomingPurchaseCandidate(
    int SourceRowNo,
    string DocNo,
    string RefDocNo,
    string MaterialName,
    string Spec,
    string BusinessKey,
    string ContentFingerprint,
    string? ValidationError);

public sealed record ExistingPurchaseSnapshot(
    long ItemId,
    string BusinessKey,
    string ContentFingerprint,
    bool IsLocked,
    string BatchNo,
    decimal Quantity,
    decimal? DeliveryWeight,
    DateOnly? DocDate = null,
    string? SupplierName = null);

public sealed record DeduplicationRowResult(
    IncomingPurchaseCandidate Candidate,
    ImportRowBucket Bucket,
    ExistingPurchaseSnapshot? ExistingSnapshot,
    string Reason);

public sealed record DeduplicationReport(
    IReadOnlyList<DeduplicationRowResult> Rows)
{
    public int NewCount => Rows.Count(r => r.Bucket == ImportRowBucket.New);
    public int DuplicateCount => Rows.Count(r => r.Bucket == ImportRowBucket.Duplicate);
    public int ConflictCount => Rows.Count(r => r.Bucket == ImportRowBucket.Conflict);
    public int InvalidCount => Rows.Count(r => r.Bucket == ImportRowBucket.Invalid);
    public bool HasBlockingErrors => InvalidCount > 0;
}

/// <summary>
/// 三层防重中的核心行级分析器：检测文件内重复主键，并将所有待导入行分桶为 NEW / DUPLICATE / CONFLICT / INVALID。
/// </summary>
public static class DeduplicationAnalyzer
{
    public static DeduplicationReport Analyze(
        IReadOnlyList<IncomingPurchaseCandidate> incomingRows,
        IReadOnlyDictionary<string, ExistingPurchaseSnapshot> existingByBusinessKey)
    {
        var results = new List<DeduplicationRowResult>(incomingRows.Count);
        var seenInFile = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (IncomingPurchaseCandidate row in incomingRows)
        {
            if (!string.IsNullOrWhiteSpace(row.ValidationError))
            {
                results.Add(new DeduplicationRowResult(
                    row,
                    ImportRowBucket.Invalid,
                    null,
                    row.ValidationError!));
                continue;
            }

            if (string.IsNullOrWhiteSpace(row.BusinessKey))
            {
                results.Add(new DeduplicationRowResult(
                    row,
                    ImportRowBucket.Invalid,
                    null,
                    "无法生成唯一业务防重键（单号或货品名称缺失）。"));
                continue;
            }

            if (seenInFile.TryGetValue(row.BusinessKey, out int firstRowNo))
            {
                results.Add(new DeduplicationRowResult(
                    row,
                    ImportRowBucket.Invalid,
                    null,
                    $"导入文件内部存在重复明细：与第 {firstRowNo} 行的「单号+引用单号+货品名称+规格」完全相同。"));
                continue;
            }

            seenInFile[row.BusinessKey] = row.SourceRowNo;

            if (existingByBusinessKey.TryGetValue(row.BusinessKey, out ExistingPurchaseSnapshot? existing))
            {
                if (string.Equals(existing.ContentFingerprint, row.ContentFingerprint, StringComparison.Ordinal))
                {
                    results.Add(new DeduplicationRowResult(
                        row,
                        ImportRowBucket.Duplicate,
                        existing,
                        $"与历史批次 {existing.BatchNo} 中已入库记录完全一致（默认跳过）。"));
                }
                else
                {
                    string lockNote = existing.IsLocked
                        ? "【原记录已对账锁定，禁止直接覆盖】"
                        : "请人工核对并选择跳过或覆盖更新。";
                    results.Add(new DeduplicationRowResult(
                        row,
                        ImportRowBucket.Conflict,
                        existing,
                        $"主键已在批次 {existing.BatchNo} 中存在，但数量/重量/备注等字段发生变更。{lockNote}"));
                }
            }
            else
            {
                results.Add(new DeduplicationRowResult(
                    row,
                    ImportRowBucket.New,
                    null,
                    "新增采购明细。"));
            }
        }

        return new DeduplicationReport(results);
    }
}
