using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Engines;
using FinTally.Domain.Entities;
using FinTally.Domain.ValueObjects;

namespace FinTally.Application.Services;

public sealed class SupplierManagementService
{
    private readonly ISupplierRepository _supplierRepository;
    private readonly IMaterialRepository _materialRepository;
    private readonly IBackupService _backupService;
    private readonly IAuditLogRepository _auditLogRepository;
    private readonly IUnitOfWork _unitOfWork;

    public SupplierManagementService(
        ISupplierRepository supplierRepository,
        IMaterialRepository materialRepository,
        IBackupService backupService,
        IAuditLogRepository auditLogRepository,
        IUnitOfWork unitOfWork)
    {
        _supplierRepository = supplierRepository;
        _materialRepository = materialRepository;
        _backupService = backupService;
        _auditLogRepository = auditLogRepository;
        _unitOfWork = unitOfWork;
    }

    public Task<IReadOnlyList<SupplierWithAliases>> GetAllAsync(CancellationToken ct = default) =>
        _supplierRepository.GetAllWithAliasesAsync(ct);

    public async Task<Supplier> CreateSupplierAsync(string canonicalName, string? supplierCode = null, CancellationToken ct = default)
    {
        Supplier supplier = await _supplierRepository.GetOrCreateByCanonicalNameAsync(canonicalName, supplierCode, ct);
        await _auditLogRepository.AppendAsync("SUPPLIER_CREATE", supplier.CanonicalName, $"新增/确认供应商：{supplier.CanonicalName}", ct);
        return supplier;
    }

    public async Task BindAliasAsync(long supplierId, string supplierName, string aliasName, CancellationToken ct = default)
    {
        await _supplierRepository.AddAliasAsync(supplierId, aliasName, ct);
        await _auditLogRepository.AppendAsync("SUPPLIER_ALIAS", supplierName, $"绑定供应商简称「{aliasName}」→「{supplierName}」", ct);
    }

    public async Task RemoveAliasAsync(long supplierId, string supplierName, string aliasName, CancellationToken ct = default)
    {
        await _supplierRepository.RemoveAliasAsync(supplierId, aliasName, ct);
        await _auditLogRepository.AppendAsync("SUPPLIER_ALIAS_REMOVE", supplierName, $"解除供应商简称「{aliasName}」←「{supplierName}」", ct);
    }

    /// <summary>
    /// 合并重复供应商档案（P1-2）：将源供应商的全部价格规则、采购单据、对账会话及别名迁移到目标供应商，
    /// 合并前先执行扫描线校验，确保合并后的物料价格有效区间无冲突。
    /// </summary>
    public async Task MergeSuppliersAsync(
        long sourceSupplierId,
        long targetSupplierId,
        CancellationToken ct = default)
    {
        if (sourceSupplierId == targetSupplierId)
        {
            throw new ArgumentException("源供应商与目标供应商不能相同。");
        }

        IReadOnlyList<SupplierWithAliases> all = await _supplierRepository.GetAllWithAliasesAsync(ct);
        SupplierWithAliases src = all.FirstOrDefault(s => s.SupplierId == sourceSupplierId)
            ?? throw new InvalidOperationException($"找不到源供应商（ID={sourceSupplierId}）。");
        SupplierWithAliases dst = all.FirstOrDefault(s => s.SupplierId == targetSupplierId)
            ?? throw new InvalidOperationException($"找不到目标供应商（ID={targetSupplierId}）。");

        // 合并前检测价格区间是否冲突
        IReadOnlyList<MaterialPriceRuleView> srcRules = await _materialRepository.QueryPriceRuleViewsAsync(sourceSupplierId, includeVoided: false, ct: ct);
        IReadOnlyList<MaterialPriceRuleView> dstRules = await _materialRepository.QueryPriceRuleViewsAsync(targetSupplierId, includeVoided: false, ct: ct);

        var combinedEntries = srcRules.Concat(dstRules).Select(r => new PriceRangeEntry(
            SourceTag: $"{r.SupplierName}/规则#{r.RuleId}",
            GroupKey: TextNormalizer.NormalizeKeySegment(r.SpecCode),
            SupplierDisplay: dst.CanonicalName,
            SpecDisplay: r.SpecCode,
            EffectiveFrom: r.EffectiveFrom,
            EffectiveTo: r.EffectiveTo,
            IsVoided: r.IsVoided)).ToList();

        DateRangeCheckReport check = DateRangeOverlapChecker.Check(combinedEntries);
        if (check.HasConflicts)
        {
            throw new InvalidOperationException(
                $"合并供应商失败：合并后将产生 {check.Conflicts.Count} 处物料价格有效区间重叠冲突（首例：{check.Conflicts[0].SpecDisplay} {check.Conflicts[0].Message}），请先处理冲突规则。");
        }

        await _backupService.CreateOnlineBackupAsync("BeforeMergeSuppliers", ct);

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            IReadOnlyList<MaterialPriceRuleView> latestSrc = await _materialRepository.QueryPriceRuleViewsAsync(sourceSupplierId, includeVoided: false, ct: token);
            IReadOnlyList<MaterialPriceRuleView> latestDst = await _materialRepository.QueryPriceRuleViewsAsync(targetSupplierId, includeVoided: false, ct: token);
            var recheck = DateRangeOverlapChecker.Check(latestSrc.Concat(latestDst).Select(r => new PriceRangeEntry(
                SourceTag: $"{r.SupplierName}/规则#{r.RuleId}",
                GroupKey: TextNormalizer.NormalizeKeySegment(r.SpecCode),
                SupplierDisplay: dst.CanonicalName,
                SpecDisplay: r.SpecCode,
                EffectiveFrom: r.EffectiveFrom,
                EffectiveTo: r.EffectiveTo,
                IsVoided: r.IsVoided)).ToList());
            if (recheck.HasConflicts)
            {
                throw new InvalidOperationException(
                    $"合并供应商失败：合并后将产生 {recheck.Conflicts.Count} 处物料价格有效区间重叠冲突（首例：{recheck.Conflicts[0].SpecDisplay} {recheck.Conflicts[0].Message}），请先处理冲突规则。");
            }

            await _supplierRepository.MergeSuppliersAsync(sourceSupplierId, targetSupplierId, token);
            await _auditLogRepository.AppendAsync(
                "SUPPLIER_MERGE",
                dst.CanonicalName,
                $"已将重复供应商「{src.CanonicalName}」(ID={sourceSupplierId}) 合并至「{dst.CanonicalName}」(ID={targetSupplierId})，原名称自动转为简称别名。",
                token);
        }, ct);
    }
}
