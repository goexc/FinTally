using System.Text.Json;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Engines;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Application.Services;

/// <summary>
/// 供应商交货明细（标准采购开单格式）对账编排服务：
/// 1. 自动预检供应商标准采购开单文件并推断供应商与日期起止范围；
/// 2. 执行精确键逐行 HashJoin + 缺单号降级匹配 + 按规格汇总双视图比对；
/// 3. 持久化对账会话底稿；
/// 4. 支持「确认核销锁定」(is_locked = 1) 并自动回写单据发票号；
/// 5. 导出 4-Sheet 彩色差异报告。
/// </summary>
public sealed class ReconciliationService
{
    private readonly IFormatAExcelCodec _formatACodec;
    private readonly ISupplierRepository _supplierRepository;
    private readonly IPurchaseRepository _purchaseRepository;
    private readonly IReconciliationRepository _reconciliationRepository;
    private readonly IReconciliationReportExporter _reportExporter;
    private readonly IBackupService _backupService;
    private readonly IAuditLogRepository _auditLogRepository;

    public ReconciliationService(
        IFormatAExcelCodec formatACodec,
        ISupplierRepository supplierRepository,
        IPurchaseRepository purchaseRepository,
        IReconciliationRepository reconciliationRepository,
        IReconciliationReportExporter reportExporter,
        IBackupService backupService,
        IAuditLogRepository auditLogRepository)
    {
        _formatACodec = formatACodec;
        _supplierRepository = supplierRepository;
        _purchaseRepository = purchaseRepository;
        _reconciliationRepository = reconciliationRepository;
        _reportExporter = reportExporter;
        _backupService = backupService;
        _auditLogRepository = auditLogRepository;
    }

    public async Task<SupplierFileInspection> InspectSupplierFileAsync(string filePath, CancellationToken ct = default)
    {
        ParsedFormatAWorkbook parsed = await _formatACodec.ParseAsync(filePath, ct);

        string? detectedSup = parsed.Vouchers
            .Select(v => v.SupplierName)
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

        Supplier? matchedSup = !string.IsNullOrWhiteSpace(detectedSup)
            ? await _supplierRepository.FindByNameOrAliasAsync(detectedSup, ct)
            : null;

        var validDates = parsed.Vouchers.Where(v => v.DocDate != default).Select(v => v.DocDate).ToList();
        DateOnly? minDate = validDates.Count > 0 ? validDates.Min() : null;
        DateOnly? maxDate = validDates.Count > 0 ? validDates.Max() : null;
        int totalItems = parsed.Vouchers.Sum(v => v.Items.Count);

        return new SupplierFileInspection(
            parsed.FilePath,
            parsed.FileName,
            parsed.Vouchers.Count,
            totalItems,
            detectedSup,
            matchedSup?.Id,
            matchedSup?.CanonicalName,
            minDate,
            maxDate,
            parsed.Warnings);
    }

    public async Task<ReconciliationRunOutcome> RunReconciliationAsync(
        ReconciliationRunRequest request,
        CancellationToken ct = default)
    {
        if (request.DateFrom > request.DateTo)
        {
            throw new ArgumentException("对账起始日期不能晚于结束日期。");
        }

        if (request.ToleranceAmount < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "金额容差不能为负数。");
        }

        IReadOnlyList<SupplierWithAliases> allSuppliers = await _supplierRepository.GetAllWithAliasesAsync(ct);
        SupplierWithAliases targetSupplier = allSuppliers.FirstOrDefault(s => s.SupplierId == request.SupplierId)
            ?? throw new InvalidOperationException($"找不到指定供应商（ID={request.SupplierId}）。");

        var supplierLookup = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (SupplierWithAliases sup in allSuppliers)
        {
            supplierLookup[TextNormalizer.NormalizeSupplierName(sup.CanonicalName)] = sup.SupplierId;
            foreach (string alias in sup.Aliases)
            {
                string normAlias = TextNormalizer.NormalizeSupplierName(alias);
                if (!string.IsNullOrEmpty(normAlias))
                {
                    supplierLookup.TryAdd(normAlias, sup.SupplierId);
                }
            }
        }

        ParsedFormatAWorkbook parsed = await _formatACodec.ParseAsync(request.SupplierFilePath, ct);
        var warnings = new List<string>(parsed.Warnings);

        var candidateInvoiceByDocNo = new Dictionary<string, string>(StringComparer.Ordinal);
        var supplierRows = new List<ReconcileSupplierRow>();

        foreach (FormatAVoucherBlock voucher in parsed.Vouchers)
        {
            ct.ThrowIfCancellationRequested();
            bool supplierMatchesTarget = true;
            if (!string.IsNullOrWhiteSpace(voucher.SupplierName))
            {
                string normFileSup = TextNormalizer.NormalizeSupplierName(voucher.SupplierName);
                if (!supplierLookup.TryGetValue(normFileSup, out long fileSupId))
                {
                    supplierMatchesTarget = false;
                    warnings.Add($"单据 {voucher.DocNo} 的供应商「{voucher.SupplierName}」未在系统供应商档案或简称中匹配到，请确认文件是否正确！");
                }
                else if (fileSupId != targetSupplier.SupplierId)
                {
                    supplierMatchesTarget = false;
                    warnings.Add($"单据 {voucher.DocNo} 的供应商为「{voucher.SupplierName}」，与选定对账供应商「{targetSupplier.CanonicalName}」不一致，请确认文件是否正确！");
                }
            }

            if (supplierMatchesTarget && !string.IsNullOrWhiteSpace(voucher.DocNo) && !string.IsNullOrWhiteSpace(voucher.InvoiceNo))
            {
                candidateInvoiceByDocNo[TextNormalizer.NormalizeKeySegment(voucher.DocNo)] = voucher.InvoiceNo;
            }

            foreach (FormatAItemRow item in voucher.Items)
            {
                supplierRows.Add(new ReconcileSupplierRow(
                    SourceRowNo: item.SourceRowNo,
                    DocNo: string.IsNullOrWhiteSpace(voucher.DocNo) ? null : voucher.DocNo,
                    DocDate: voucher.DocDate == default ? null : voucher.DocDate,
                    InvoiceNo: voucher.InvoiceNo,
                    RefDocNo: string.IsNullOrWhiteSpace(item.RefDocNo) ? null : item.RefDocNo,
                    MaterialName: item.MaterialName,
                    Spec: item.Spec,
                    Quantity: item.Quantity,
                    DeliveryWeight: item.DeliveryWeight,
                    DrawingWeight: item.DrawingWeight,
                    UnitWeightDeviation: item.UnitWeightDeviation,
                    UnitPrice: item.TaxInclusiveUnitPrice,
                    NetAmount: item.NetAmount,
                    TaxAmount: item.TaxAmount,
                    GrossAmount: item.GrossAmount,
                    TaxRate: item.TaxRate));
            }
        }

        IReadOnlyList<ReconcileInternalRow> internalRows =
            await _purchaseRepository.QueryInternalRowsForReconcileAsync(
                request.SupplierId, request.DateFrom, request.DateTo, request.FilterByRefYearMonth, ct);

        decimal roundedTolerance = FinanceMath.RoundAmount(request.ToleranceAmount);
        ReconciliationResult engineResult = ReconciliationEngine.Reconcile(
            internalRows, supplierRows, roundedTolerance);

        // 仅允许对属于目标供应商且该单据所有行全部匹配通过（无差异、无未匹配行）的单据回写发票号
        var voucherInvoiceMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (candidateInvoiceByDocNo.Count > 0)
        {
            var docStats = new Dictionary<string, (int Matched, int Discrepancies)>(StringComparer.Ordinal);
            foreach (ReconcileLineResult line in engineResult.Lines)
            {
                string normDoc = TextNormalizer.NormalizeKeySegment(line.DocNo);
                if (string.IsNullOrEmpty(normDoc)) continue;
                docStats.TryGetValue(normDoc, out var stat);
                if (line.MatchStatus is ReconcileMatchStatus.Matched or ReconcileMatchStatus.MatchedTolerance)
                {
                    docStats[normDoc] = (stat.Matched + 1, stat.Discrepancies);
                }
                else
                {
                    docStats[normDoc] = (stat.Matched, stat.Discrepancies + 1);
                }
            }

            foreach (KeyValuePair<string, string> kv in candidateInvoiceByDocNo)
            {
                if (docStats.TryGetValue(kv.Key, out var stat) && stat.Matched > 0 && stat.Discrepancies == 0)
                {
                    voucherInvoiceMap[kv.Key] = kv.Value;
                }
            }
        }

        string sessionNo = $"REC-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";
        var session = new ReconciliationSession
        {
            SessionNo = sessionNo,
            SupplierId = request.SupplierId,
            DateFrom = request.DateFrom,
            DateTo = request.DateTo,
            SupplierFileName = parsed.FileName,
            SupplierFileSha256 = parsed.FileSha256,
            ToleranceAmount = roundedTolerance,
            InternalCount = engineResult.InternalCount,
            SupplierCount = engineResult.SupplierCount,
            MatchedCount = engineResult.MatchedCount,
            ToleranceMatchedCount = engineResult.ToleranceMatchedCount,
            DiscrepancyCount = engineResult.DiscrepancyCount,
            InternalGrossTotal = engineResult.InternalGrossTotal,
            SupplierGrossTotal = engineResult.SupplierGrossTotal,
            DiffGrossTotal = engineResult.DiffGrossTotal,
            Status = ReconciliationSessionStatus.Draft
        };

        var dbItems = engineResult.Lines.Select(line => new ReconciliationItem
        {
            MatchType = line.MatchType,
            MatchStatus = line.MatchStatus,
            PurchaseItemId = line.InternalRow?.PurchaseItemId,
            SupplierRowNo = line.SupplierRow?.SourceRowNo,
            BusinessKey = line.BusinessKey,
            DocNo = line.DocNo,
            RefDocNo = line.RefDocNo,
            MaterialName = line.MaterialName,
            Spec = line.Spec,
            InternalQty = line.InternalRow?.Quantity,
            SupplierQty = line.SupplierRow?.Quantity,
            InternalWeight = line.InternalRow?.DeliveryWeight,
            SupplierWeight = line.SupplierRow?.DeliveryWeight,
            InternalGross = line.InternalRow?.GrossAmount,
            SupplierGross = line.SupplierRow?.GrossAmount,
            DiffGross = line.DiffGross,
            DiffSummary = line.DiffSummary,
            DetailJson = JsonSerializer.Serialize(new
            {
                Internal = line.InternalRow,
                Supplier = line.SupplierRow
            })
        }).ToList();

        await _reconciliationRepository.SaveSessionAsync(session, dbItems, ct);

        await _auditLogRepository.AppendAsync(
            "RECONCILE_RUN",
            sessionNo,
            $"执行供应商对账（{targetSupplier.CanonicalName}，{request.DateFrom:yyyy-MM-dd}~{request.DateTo:yyyy-MM-dd}）：一致 {engineResult.MatchedCount}、尾差通过 {engineResult.ToleranceMatchedCount}、差异 {engineResult.DiscrepancyCount}、净差额 ¥{FinanceMath.FormatAmount2(engineResult.DiffGrossTotal)}",
            ct);

        return new ReconciliationRunOutcome(session, targetSupplier.CanonicalName, engineResult, warnings, voucherInvoiceMap);
    }

    public async Task<(int LockedItems, int InvoicesWrittenBack)> ConfirmAndLockSessionAsync(
        ReconciliationRunOutcome outcome,
        CancellationToken ct = default)
    {
        if (outcome.Session.Status == ReconciliationSessionStatus.Confirmed)
        {
            throw new InvalidOperationException("该对账会话已确认核销，无需重复操作。");
        }

        await _backupService.CreateOnlineBackupAsync($"BeforeReconcileConfirm_{outcome.Session.SessionNo}", ct);

        var itemUpdates = new List<(long PurchaseItemId, ReconcileStatus Status, bool ShouldLock)>();
        foreach (ReconcileLineResult line in outcome.Result.Lines)
        {
            if (line.InternalRow is null)
            {
                continue;
            }

            (ReconcileStatus status, bool shouldLock) = line.MatchStatus switch
            {
                ReconcileMatchStatus.Matched => (ReconcileStatus.Matched, true),
                ReconcileMatchStatus.MatchedTolerance => (ReconcileStatus.MatchedTolerance, true),
                _ => (ReconcileStatus.Discrepancy, false)
            };

            itemUpdates.Add((line.InternalRow.PurchaseItemId, status, shouldLock));
        }

        (int locked, int invoices) = await _reconciliationRepository.ConfirmAndLockSessionAsync(
            outcome.Session.Id,
            itemUpdates,
            outcome.VoucherInvoiceMap,
            ct,
            outcome.Session.SupplierId);

        outcome.Session.Status = ReconciliationSessionStatus.Confirmed;

        await _auditLogRepository.AppendAsync(
            "RECONCILE_CONFIRM",
            outcome.Session.SessionNo,
            $"确认核销对账会话 {outcome.Session.SessionNo}：锁定已匹配明细 {locked} 行，自动回写单据发票号 {invoices} 张。",
            ct);

        return (locked, invoices);
    }

    public async Task Export4SheetReportAsync(
        string outputPath,
        ReconciliationRunOutcome outcome,
        CancellationToken ct = default)
    {
        await _reportExporter.Export4SheetReportAsync(outputPath, outcome, ct);
        await _auditLogRepository.AppendAsync(
            "RECONCILE_EXPORT",
            outcome.Session.SessionNo,
            $"导出 4-Sheet 对账差异报告：{Path.GetFileName(outputPath)}（差异 {outcome.Result.DiscrepancyCount} 笔）",
            ct);
    }

    public Task<IReadOnlyList<ReconciliationSessionSummaryView>> GetRecentSessionsAsync(
        int limit = 50,
        CancellationToken ct = default) =>
        _reconciliationRepository.GetRecentSessionsAsync(limit, ct);

    public Task<IReadOnlyList<ReconciliationItemHistoryView>> GetSessionItemsAsync(
        long sessionId,
        CancellationToken ct = default) =>
        _reconciliationRepository.GetSessionItemsAsync(sessionId, ct);

    public async Task UpdateResolutionNoteAsync(long itemId, string? note, CancellationToken ct = default)
    {
        await _reconciliationRepository.UpdateResolutionNoteAsync(itemId, note, ct);
        await _auditLogRepository.AppendAsync("RECONCILE_NOTE", $"ReconItem#{itemId}", $"更新对账差异处理备注：{note}", ct);
    }

    /// <summary>
    /// 反核销并解锁指定对账会话关联的采购明细（P1-3 审计逃生阀）。
    /// </summary>
    public async Task<int> UnconfirmAndUnlockSessionAsync(
        long sessionId,
        string sessionNo,
        string reason,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("反核销解锁必须填写操作原因，以便财务审计追踪。", nameof(reason));
        }

        await _backupService.CreateOnlineBackupAsync($"BeforeUnconfirm_{sessionNo}", ct);
        int unlocked = await _reconciliationRepository.UnconfirmAndUnlockSessionAsync(sessionId, ct);

        await _auditLogRepository.AppendAsync(
            "RECONCILE_UNCONFIRM",
            sessionNo,
            $"反核销对账会话 {sessionNo}，解锁 {unlocked} 行采购明细。原因：{reason.Trim()}",
            ct);

        return unlocked;
    }
}
