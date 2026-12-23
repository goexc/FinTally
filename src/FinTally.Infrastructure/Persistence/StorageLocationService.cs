using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using Microsoft.Data.Sqlite;

namespace FinTally.Infrastructure.Persistence;

/// <summary>
/// 账套数据目录检测、安全在线迁移与已有账套挂载服务。
/// 迁移过程通过 SQLite VACUUM INTO 一致性热快照 + 完整性校验完成，绝不直接拷贝可能残留 WAL 的在线库，
/// 且永久保留旧目录作为兜底副本。
/// </summary>
public sealed class StorageLocationService : IStorageLocationService
{
    private readonly IBackupService _backupService;
    private readonly IReadOnlyList<string> _protectedSystemRoots;
    private readonly string _systemDriveRoot;

    public StorageLocationInfo CurrentLocation { get; }

    public StorageLocationService(
        StorageLocationInfo currentLocation,
        IBackupService backupService,
        IReadOnlyList<string>? protectedSystemRoots = null,
        string? systemDriveRoot = null)
    {
        CurrentLocation = currentLocation;
        _backupService = backupService;
        _protectedSystemRoots = protectedSystemRoots ?? StorageLocationResolver.GetProtectedSystemRoots();
        _systemDriveRoot = systemDriveRoot ?? StorageLocationResolver.GetSystemDriveRoot();
    }

    public async Task<TargetDirectoryInspectionResult> InspectTargetDirectoryAsync(
        string targetDataRoot,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetDataRoot))
        {
            return new TargetDirectoryInspectionResult(false, string.Empty, false, false, false, "目标数据目录不能为空。");
        }

        string trimmed = targetDataRoot.Trim();
        if (!Path.IsPathRooted(trimmed))
        {
            return new TargetDirectoryInspectionResult(false, trimmed, false, false, false, "目标数据目录必须是完整的绝对路径（例如 D:\\FinTallyData）。");
        }

        string normalized;
        try
        {
            normalized = StorageLocationResolver.NormalizeDirectoryPath(trimmed);
        }
        catch (Exception ex)
        {
            return new TargetDirectoryInspectionResult(false, trimmed, false, false, false, $"目录路径格式无效：{ex.Message}");
        }

        // 若用户误选了内层 data 目录（例如 D:\FinTallyData\data），自动规整到其上级账套根目录
        if (string.Equals(Path.GetFileName(normalized), "data", StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(normalized, "fintally.db")))
        {
            string? parent = Path.GetDirectoryName(normalized);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                normalized = StorageLocationResolver.NormalizeDirectoryPath(parent);
            }
        }

        bool isOnSystemDrive = StorageLocationResolver.IsOnSameDrive(normalized, _systemDriveRoot);

        if (StorageLocationResolver.IsDriveRootPath(normalized))
        {
            return new TargetDirectoryInspectionResult(
                false,
                normalized,
                false,
                false,
                isOnSystemDrive,
                "请勿直接选择磁盘根目录，请指定专用子目录（例如 D:\\FinTallyData）。");
        }

        if (StorageLocationResolver.IsInsideAnyDirectory(normalized, _protectedSystemRoots))
        {
            return new TargetDirectoryInspectionResult(
                false,
                normalized,
                false,
                false,
                isOnSystemDrive,
                "目标路径位于系统受保护目录（Program Files / Windows），普通用户无写权限，请选择其他目录。");
        }

        if (StorageLocationResolver.IsSameOrNestedPath(normalized, CurrentLocation.DataRootDirectory))
        {
            return new TargetDirectoryInspectionResult(
                false,
                normalized,
                false,
                false,
                isOnSystemDrive,
                "目标目录不能与当前数据目录相同或存在父子嵌套关系，请选择独立目录。");
        }

        if (!StorageLocationResolver.TryProbeDirectoryWritable(normalized, createIfMissing: false, out string? writeError))
        {
            return new TargetDirectoryInspectionResult(
                false,
                normalized,
                false,
                false,
                isOnSystemDrive,
                $"目标目录不可写或磁盘未就绪：{writeError}");
        }

        string candidateDbPath = Path.Combine(normalized, "data", "fintally.db");
        bool hasExistingDb = File.Exists(candidateDbPath);
        bool existingDbValid = false;

        if (hasExistingDb)
        {
            existingDbValid = await VerifyFinTallyDatabaseAsync(candidateDbPath, ct);
        }

        string message = hasExistingDb
            ? existingDbValid
                ? "检测到目标目录已存在有效的 FinTally 历史账套，可直接选择「挂载已有账套」恢复。"
                : "检测到目标目录存在 data\\fintally.db，但未通过完整性或 FinTally 账套结构校验，请勿直接覆盖。"
            : isOnSystemDrive
                ? "目标目录可写，但仍位于系统盘，建议优先选择非系统盘（如 D:\\FinTallyData）。"
                : "目标目录位于非系统盘且可写，适合安全存放财务账套与热备份。";

        return new TargetDirectoryInspectionResult(
            IsValid: true,
            NormalizedDataRoot: normalized,
            HasExistingDatabase: hasExistingDb,
            ExistingDatabaseValid: existingDbValid,
            IsOnSystemDrive: isOnSystemDrive,
            Message: message);
    }

    public async Task<DataRootSwitchResult> SwitchOrMigrateDataRootAsync(
        string targetDataRoot,
        DataRootSwitchMode switchMode,
        CancellationToken ct = default)
    {
        if (CurrentLocation.Mode == StorageLocationMode.PortableDirectory)
        {
            throw new InvalidOperationException(
                "当前正处于便携模式（应用根目录存在 portable.mode 标记文件）。如需切换至自定义目录，请先移除或编辑应用根目录下的 portable.mode。");
        }

        TargetDirectoryInspectionResult inspection = await InspectTargetDirectoryAsync(targetDataRoot, ct);
        if (!inspection.IsValid)
        {
            throw new InvalidOperationException(inspection.Message);
        }

        string targetRoot = inspection.NormalizedDataRoot;
        string targetDataDir = Path.Combine(targetRoot, "data");
        string targetBackupDir = Path.Combine(targetRoot, "backups");
        string targetLogDir = Path.Combine(targetRoot, "logs");
        string targetDbPath = Path.Combine(targetDataDir, "fintally.db");

        if (switchMode == DataRootSwitchMode.AttachExistingLedger)
        {
            if (!inspection.HasExistingDatabase)
            {
                throw new InvalidOperationException(
                    "目标目录中未发现已有账套文件（data\\fintally.db）。如需将当前账套迁移过去，请选择「迁移当前账套」。");
            }

            if (!inspection.ExistingDatabaseValid)
            {
                throw new InvalidOperationException(
                    "目标目录中的 data\\fintally.db 未通过 SQLite 完整性或 FinTally 账套结构校验，已阻止挂载。");
            }

            Directory.CreateDirectory(targetBackupDir);
            Directory.CreateDirectory(targetLogDir);
            EnsureSafetyNoticeFiles(targetRoot);

            StorageLocationResolver.SaveBootstrapConfig(
                CurrentLocation.BootstrapConfigFilePath,
                targetRoot,
                initialSetupCompleted: true);

            return new DataRootSwitchResult(
                TargetDataRoot: targetRoot,
                TargetDatabasePath: targetDbPath,
                SwitchMode: switchMode,
                CopiedBackupCount: 0,
                RestartRequired: true,
                Summary: $"已绑定已有历史账套目录：{targetRoot}。重启 FinTally 后立即加载该账套。");
        }

        // MigrateCurrentLedger 模式：严禁覆盖目标目录已存在的账套库
        if (inspection.HasExistingDatabase)
        {
            throw new InvalidOperationException(
                "目标目录已存在历史账套文件（data\\fintally.db）。为防止意外覆盖历史账套，请选择空白目录迁移，或改用「挂载已有账套」。");
        }

        Directory.CreateDirectory(targetDataDir);
        Directory.CreateDirectory(targetBackupDir);
        Directory.CreateDirectory(targetLogDir);

        string stagingDbPath = Path.Combine(targetDataDir, $"fintally_migrate_{Guid.NewGuid():N}.tmp");
        bool targetDbMoved = false;
        int copiedBackups = 0;
        try
        {
            // 通过 VACUUM INTO 生成事务一致、零 WAL 残留的迁移主库快照，并完成完整性校验
            await _backupService.ExportBackupSnapshotAsync(stagingDbPath, ct);
            ClearReadOnlyIfNeeded(stagingDbPath);
            File.Move(stagingDbPath, targetDbPath, overwrite: false);
            targetDbMoved = true;
            ClearReadOnlyIfNeeded(targetDbPath);

            copiedBackups = CopyExistingBackups(CurrentLocation.BackupDirectory, targetBackupDir);
            EnsureSafetyNoticeFiles(targetRoot);

            StorageLocationResolver.SaveBootstrapConfig(
                CurrentLocation.BootstrapConfigFilePath,
                targetRoot,
                initialSetupCompleted: true);
        }
        catch
        {
            // 若后续复制备份或写入引导配置失败，回滚已移动的目标库，避免残留文件永久阻塞下次重试
            if (targetDbMoved && File.Exists(targetDbPath))
            {
                try
                {
                    ClearReadOnlyIfNeeded(targetDbPath);
                    File.Delete(targetDbPath);
                }
                catch
                {
                    // 忽略回滚清理异常，优先抛出原始失败原因
                }
            }

            throw;
        }
        finally
        {
            if (File.Exists(stagingDbPath))
            {
                try
                {
                    ClearReadOnlyIfNeeded(stagingDbPath);
                    File.Delete(stagingDbPath);
                }
                catch
                {
                    // 忽略临时文件清理异常
                }
            }
        }

        return new DataRootSwitchResult(
            TargetDataRoot: targetRoot,
            TargetDatabasePath: targetDbPath,
            SwitchMode: switchMode,
            CopiedBackupCount: copiedBackups,
            RestartRequired: true,
            Summary: $"已完成账套一致性迁移至 {targetRoot}（同步复制历史热备份 {copiedBackups} 份，原目录文件已完整保留作为兜底）。请重启 FinTally 生效。");
    }

    public void EnsureSafetyNoticeFiles(string dataRootDirectory, string? mirrorDirectory = null) =>
        StorageLocationResolver.EnsureSafetyNoticeFiles(dataRootDirectory, mirrorDirectory);

    private static int CopyExistingBackups(string sourceBackupDir, string targetBackupDir)
    {
        if (!Directory.Exists(sourceBackupDir))
        {
            return 0;
        }

        int copied = 0;
        Directory.CreateDirectory(targetBackupDir);

        foreach (FileInfo file in new DirectoryInfo(sourceBackupDir).GetFiles("fintally_*.db"))
        {
            string destPath = Path.Combine(targetBackupDir, file.Name);
            if (File.Exists(destPath))
            {
                continue;
            }

            File.Copy(file.FullName, destPath, overwrite: false);
            copied++;
        }

        // 同步复制已星标锁定的备份清单
        string lockManifestSource = Path.Combine(sourceBackupDir, SqliteBackupService.PinnedManifestFileName);
        if (File.Exists(lockManifestSource))
        {
            string lockManifestDest = Path.Combine(targetBackupDir, SqliteBackupService.PinnedManifestFileName);
            File.Copy(lockManifestSource, lockManifestDest, overwrite: true);
        }

        return copied;
    }

    private static async Task<bool> VerifyFinTallyDatabaseAsync(string dbFilePath, CancellationToken ct)
    {
        try
        {
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = dbFilePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            };

            await using var conn = new SqliteConnection(csb.ToString());
            await conn.OpenAsync(ct);

            await using (SqliteCommand checkCmd = conn.CreateCommand())
            {
                checkCmd.CommandText = "PRAGMA integrity_check;";
                string? integrity = (await checkCmd.ExecuteScalarAsync(ct))?.ToString();
                if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            await using (SqliteCommand schemaCmd = conn.CreateCommand())
            {
                schemaCmd.CommandText = """
                    SELECT COUNT(*) FROM sqlite_master
                    WHERE type = 'table' AND name IN ('app_settings', 'suppliers', 'purchase_items');
                    """;
                long matchedTables = Convert.ToInt64(await schemaCmd.ExecuteScalarAsync(ct) ?? 0L);
                return matchedTables == 3;
            }
        }
        catch
        {
            return false;
        }
    }

    private static void ClearReadOnlyIfNeeded(string filePath)
    {
        if (!File.Exists(filePath)) return;
        FileAttributes attrs = File.GetAttributes(filePath);
        if ((attrs & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
        }
    }
}
