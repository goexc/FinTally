using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Enums;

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
        string mirrorNote = backup.MirroredSuccessfully
            ? "，已同步至镜像备份目录"
            : !string.IsNullOrWhiteSpace(backup.MirrorWarning)
                ? $"，镜像同步告警：{backup.MirrorWarning}"
                : string.Empty;
        decimal sizeKb = Math.Round(backup.SizeBytes / 1024m, 1, MidpointRounding.AwayFromZero);
        string reasonDisplay = DomainDisplayLabels.FormatBackupReason(reason);
        await _auditLogRepository.AppendAsync(
            "BACKUP",
            backup.FileName,
            $"已创建本地热备份：{backup.FileName}（{sizeKb:F1} KB，原因：{reasonDisplay}{mirrorNote}）",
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

    public async Task<bool> SetBackupPinnedAsync(string backupFileName, bool isPinned, CancellationToken ct = default)
    {
        bool changed = _backupService.SetBackupPinned(backupFileName, isPinned);
        if (changed)
        {
            await _auditLogRepository.AppendAsync(
                isPinned ? "BACKUP_PIN" : "BACKUP_UNPIN",
                backupFileName,
                isPinned
                    ? $"已锁定重要备份免受自动轮转清理：{backupFileName}"
                    : $"已解除备份锁定状态：{backupFileName}",
                ct);
        }

        return changed;
    }

    public async Task<BackupInfo> ExportBackupSnapshotAsync(string destinationFilePath, CancellationToken ct = default)
    {
        BackupInfo exported = await _backupService.ExportBackupSnapshotAsync(destinationFilePath, ct);
        decimal sizeKb = Math.Round(exported.SizeBytes / 1024m, 1, MidpointRounding.AwayFromZero);
        await _auditLogRepository.AppendAsync(
            "BACKUP_EXPORT",
            exported.FileName,
            $"已导出完整校验账套快照至：{exported.FilePath}（{sizeKb:F1} KB）",
            ct);
        return exported;
    }

    public async Task<MirrorSyncResult> SyncBackupsToMirrorAsync(CancellationToken ct = default)
    {
        MirrorSyncResult result = await _backupService.SyncBackupsToMirrorAsync(ct);
        await _auditLogRepository.AppendAsync(
            "BACKUP_MIRROR_SYNC",
            result.MirrorDirectory,
            $"镜像目录同步完成：新同步 {result.CopiedCount} 份，已存在跳过 {result.SkippedExistingCount} 份，失败 {result.FailedCount} 份（目录：{result.MirrorDirectory}）",
            ct);
        return result;
    }
}
