using FinTally.Application.Abstractions;
using FinTally.Application.Models;

namespace FinTally.Application.Services;

/// <summary>
/// 系统管理与高危数据维护服务。
/// 负责账套数据量统计与受严格责任声明校验保护的「清空全部数据」原子操作。
/// </summary>
public sealed class SystemMaintenanceService
{
    public const string RequiredClearAllConfirmationPhrase = "我要清空系统的全部数据，一切责任由我本人承担";
    public const string PreClearBackupReason = "PreClearAllDataSafety";

    private readonly ISystemMaintenanceRepository _maintenanceRepository;
    private readonly IBackupService _backupService;

    public SystemMaintenanceService(
        ISystemMaintenanceRepository maintenanceRepository,
        IBackupService backupService)
    {
        _maintenanceRepository = maintenanceRepository;
        _backupService = backupService;
    }

    public static bool IsValidClearAllConfirmationPhrase(string? input) =>
        string.Equals(input, RequiredClearAllConfirmationPhrase, StringComparison.Ordinal);

    public Task<SystemDataStatistics> GetDataStatisticsAsync(CancellationToken ct = default) =>
        _maintenanceRepository.GetDataStatisticsAsync(ct);

    /// <summary>
    /// 清空系统全部业务数据（含已核销锁定记录与历史审计日志），同时保留系统参数配置与历史热备份文件。
    /// 执行前强制校验用户输入与规定责任声明完全一致，并自动创建一份清空前安全热备份。
    /// </summary>
    public async Task<ClearAllDataResult> ClearAllDataAsync(
        string confirmationPhrase,
        CancellationToken ct = default)
    {
        if (!IsValidClearAllConfirmationPhrase(confirmationPhrase))
        {
            throw new ArgumentException(
                $"二次确认声明校验未通过，必须逐字输入「{RequiredClearAllConfirmationPhrase}」。",
                nameof(confirmationPhrase));
        }

        SystemDataStatistics beforeStats = await _maintenanceRepository.GetDataStatisticsAsync(ct);

        // 兜底保护：清空前无条件创建一份经过完整性校验的在线热备份快照
        BackupInfo safetyBackup = await _backupService.CreateOnlineBackupAsync(PreClearBackupReason, ct);

        string auditSummary =
            $"用户通过双层确认并完整输入责任声明，已清空系统全部业务数据（清理采购单据 {beforeStats.VoucherCount} 张 / 明细 {beforeStats.PurchaseItemCount} 行[含已核销锁定 {beforeStats.LockedPurchaseItemCount} 行]、核算结果 {beforeStats.CalculationCount} 条、物料 {beforeStats.MaterialCount} 种 / 价格规则 {beforeStats.PriceRuleCount} 条、供应商 {beforeStats.SupplierCount} 家 / 简称 {beforeStats.SupplierAliasCount} 条、对账会话 {beforeStats.ReconciliationSessionCount} 次 / 差异行 {beforeStats.ReconciliationItemCount} 条、导入批次 {beforeStats.ImportBatchCount} 批、历史审计日志 {beforeStats.AuditLogCount} 条）；已自动留存清空前安全热备份：{safetyBackup.FileName}";

        await _maintenanceRepository.ClearAllBusinessDataAsync(
            safetyBackup.FileName,
            auditSummary,
            ct);

        return new ClearAllDataResult(
            ClearedStatistics: beforeStats,
            SafetyBackup: safetyBackup,
            ClearedAtLocal: DateTime.Now);
    }
}
