using FinTally.Application.Abstractions;
using FinTally.Application.Models;

namespace FinTally.Application.Services;

public sealed class SystemOverviewService
{
    private readonly IPurchaseRepository _purchaseRepository;
    private readonly IBackupService _backupService;
    private readonly IAuditLogRepository _auditLogRepository;

    public SystemOverviewService(
        IPurchaseRepository purchaseRepository,
        IBackupService backupService,
        IAuditLogRepository auditLogRepository)
    {
        _purchaseRepository = purchaseRepository;
        _backupService = backupService;
        _auditLogRepository = auditLogRepository;
    }

    public async Task<DashboardSummary> GetSummaryAsync(CancellationToken ct = default)
    {
        BackupInfo? latestBackup = _backupService.ListBackups().FirstOrDefault();
        return await _purchaseRepository.GetDashboardSummaryAsync(latestBackup, ct);
    }

    public async Task<BackupInfo> CreateManualBackupAsync(string reason = "ManualBackup", CancellationToken ct = default)
    {
        BackupInfo backup = await _backupService.CreateOnlineBackupAsync(reason, ct);
        await _auditLogRepository.AppendAsync(
            "BACKUP",
            backup.FileName,
            $"已创建本地热备份：{backup.FileName}（{backup.SizeBytes / 1024.0:F1} KB，原因：{reason}）",
            ct);
        return backup;
    }

    public IReadOnlyList<BackupInfo> ListBackups() => _backupService.ListBackups();

    public async Task RestoreBackupAsync(string backupFilePath, CancellationToken ct = default)
    {
        await _backupService.RestoreFromBackupAsync(backupFilePath, ct);
        await _auditLogRepository.AppendAsync(
            "RESTORE",
            Path.GetFileName(backupFilePath),
            $"已从备份文件恢复数据库：{Path.GetFileName(backupFilePath)}",
            ct);
    }
}
