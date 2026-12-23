using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using Microsoft.Data.Sqlite;

namespace FinTally.Infrastructure.Persistence;

/// <summary>
/// 基于 SQLite VACUUM INTO 的在线热备份、只读防误改保护、重要备份星标锁定、外部镜像同步与安全恢复服务。
/// 修复 P0-3：恢复历史备份时保护目标备份免被 PruneOldBackups 误删，并通过暂存文件原子替换主库。
/// </summary>
public sealed partial class SqliteBackupService : IBackupService
{
    public const string PinnedManifestFileName = "backup_locks.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly DatabaseOptions _options;

    [GeneratedRegex(@"[^A-Za-z0-9_\u4e00-\u9fa5\-]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeFileCharsRegex();

    public SqliteBackupService(ISqliteConnectionFactory connectionFactory, DatabaseOptions options)
    {
        _connectionFactory = connectionFactory;
        _options = options;

        if (!string.IsNullOrWhiteSpace(_options.BackupDirectory))
        {
            Directory.CreateDirectory(_options.BackupDirectory);
        }
    }

    public Task<BackupInfo> CreateOnlineBackupAsync(string reason, CancellationToken ct = default) =>
        CreateOnlineBackupInternalAsync(reason, protectedFilePath: null, ct);

    private async Task<BackupInfo> CreateOnlineBackupInternalAsync(
        string reason,
        string? protectedFilePath,
        CancellationToken ct)
    {
        string backupDir = GetBackupDirectory();
        Directory.CreateDirectory(backupDir);

        string safeReason = string.IsNullOrWhiteSpace(reason)
            ? "Backup"
            : UnsafeFileCharsRegex().Replace(reason.Trim(), "_");
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        string fileName = $"fintally_{stamp}_{safeReason}.db";
        string targetPath = Path.Combine(backupDir, fileName);

        await VacuumIntoFileAsync(targetPath, ct);
        await VerifyIntegrityAsync(targetPath, ct);

        bool isReadOnly = false;
        if (_options.ProtectBackupFilesReadOnly)
        {
            isReadOnly = TryApplyReadOnlyAttribute(targetPath);
        }

        HashSet<string> pinned = LoadPinnedSet(backupDir);
        PruneOldBackups(backupDir, protectedFilePath, pinned);

        bool mirroredSuccessfully = false;
        string? mirrorFilePath = null;
        string? mirrorWarning = null;

        if (TryGetValidMirrorDirectory(backupDir, out string? mirrorDir, out string? mirrorValidationWarning))
        {
            (mirroredSuccessfully, mirrorFilePath, mirrorWarning) =
                await TryMirrorSingleBackupAsync(targetPath, mirrorDir!, fileName, pinned, ct);
        }
        else if (!string.IsNullOrWhiteSpace(mirrorValidationWarning))
        {
            mirrorWarning = mirrorValidationWarning;
        }

        var fileInfo = new FileInfo(targetPath);
        return new BackupInfo(
            FilePath: targetPath,
            FileName: fileInfo.Name,
            SizeBytes: fileInfo.Length,
            CreatedAtLocal: fileInfo.CreationTime,
            Reason: safeReason,
            IsPinned: pinned.Contains(fileInfo.Name),
            IsReadOnly: isReadOnly || fileInfo.IsReadOnly,
            MirroredSuccessfully: mirroredSuccessfully,
            MirrorFilePath: mirrorFilePath,
            MirrorWarning: mirrorWarning);
    }

    public IReadOnlyList<BackupInfo> ListBackups()
    {
        string backupDir = GetBackupDirectory();
        if (!Directory.Exists(backupDir))
        {
            return [];
        }

        HashSet<string> pinned = LoadPinnedSet(backupDir);
        bool hasMirrorDir = TryGetValidMirrorDirectory(backupDir, out string? mirrorDir, out _);

        return new DirectoryInfo(backupDir)
            .GetFiles("fintally_*.db")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f =>
            {
                string stem = Path.GetFileNameWithoutExtension(f.Name);
                string[] parts = stem.Split('_', 5);
                string reason = parts.Length >= 5 ? parts[4] : "Backup";
                string? expectedMirror = hasMirrorDir && !string.IsNullOrWhiteSpace(mirrorDir)
                    ? Path.Combine(mirrorDir, f.Name)
                    : null;
                bool hasMirrorFile = expectedMirror is not null && File.Exists(expectedMirror);
                return new BackupInfo(
                    FilePath: f.FullName,
                    FileName: f.Name,
                    SizeBytes: f.Length,
                    CreatedAtLocal: f.LastWriteTime,
                    Reason: reason,
                    IsPinned: pinned.Contains(f.Name),
                    IsReadOnly: f.IsReadOnly,
                    MirroredSuccessfully: hasMirrorFile,
                    MirrorFilePath: hasMirrorFile ? expectedMirror : null);
            })
            .ToList();
    }

    public bool SetBackupPinned(string backupFileName, bool isPinned)
    {
        if (string.IsNullOrWhiteSpace(backupFileName))
        {
            throw new ArgumentException("备份文件名不能为空。", nameof(backupFileName));
        }

        string normalizedName = Path.GetFileName(backupFileName.Trim());
        string backupDir = GetBackupDirectory();
        string fullPath = Path.Combine(backupDir, normalizedName);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("指定的备份文件不存在，无法更新锁定状态。", fullPath);
        }

        HashSet<string> pinned = LoadPinnedSet(backupDir);
        bool changed = isPinned
            ? pinned.Add(normalizedName)
            : pinned.Remove(normalizedName);

        if (changed)
        {
            // 顺带清理清单中已不存在的陈旧条目
            pinned.RemoveWhere(name => !File.Exists(Path.Combine(backupDir, name)));
            SavePinnedSet(backupDir, pinned);

            if (isPinned && _options.ProtectBackupFilesReadOnly)
            {
                TryApplyReadOnlyAttribute(fullPath);
            }

            if (TryGetValidMirrorDirectory(backupDir, out string? mirrorDir, out _)
                && !string.IsNullOrWhiteSpace(mirrorDir)
                && Directory.Exists(mirrorDir))
            {
                try
                {
                    SavePinnedSet(mirrorDir, pinned);
                }
                catch
                {
                    // 镜像目录离线时不影响本地锁定状态
                }
            }
        }

        return changed;
    }

    public async Task<BackupInfo> ExportBackupSnapshotAsync(string destinationFilePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(destinationFilePath))
        {
            throw new ArgumentException("导出目标文件路径不能为空。", nameof(destinationFilePath));
        }

        string fullDestPath = Path.GetFullPath(destinationFilePath.Trim());
        string activeDbPath = Path.GetFullPath(_connectionFactory.DatabasePath);
        if (string.Equals(fullDestPath, activeDbPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("导出路径不能直接覆盖当前正在运行的在线主库文件。");
        }

        string? destDir = Path.GetDirectoryName(fullDestPath);
        if (!string.IsNullOrWhiteSpace(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        string stagingPath = Path.Combine(
            destDir ?? AppContext.BaseDirectory,
            $".fintally_export_{Guid.NewGuid():N}.tmp");

        try
        {
            await VacuumIntoFileAsync(stagingPath, ct);
            await VerifyIntegrityAsync(stagingPath, ct);

            ClearReadOnlyAttribute(stagingPath);
            ClearReadOnlyAttribute(fullDestPath);
            File.Move(stagingPath, fullDestPath, overwrite: true);

            var fi = new FileInfo(fullDestPath);
            return new BackupInfo(
                FilePath: fi.FullName,
                FileName: fi.Name,
                SizeBytes: fi.Length,
                CreatedAtLocal: fi.LastWriteTime,
                Reason: "ExportSnapshot",
                IsPinned: false,
                IsReadOnly: fi.IsReadOnly);
        }
        finally
        {
            if (File.Exists(stagingPath))
            {
                try
                {
                    ClearReadOnlyAttribute(stagingPath);
                    File.Delete(stagingPath);
                }
                catch
                {
                    // 忽略临时文件清理失败
                }
            }
        }
    }

    public async Task<MirrorSyncResult> SyncBackupsToMirrorAsync(CancellationToken ct = default)
    {
        string backupDir = GetBackupDirectory();
        if (string.IsNullOrWhiteSpace(_options.MirrorBackupDirectory))
        {
            throw new InvalidOperationException("尚未配置外部镜像备份目录，请先在设置中指定镜像目录并保存。");
        }

        if (!TryGetValidMirrorDirectory(backupDir, out string? mirrorDir, out string? validationError)
            || string.IsNullOrWhiteSpace(mirrorDir))
        {
            throw new InvalidOperationException(validationError ?? "外部镜像备份目录配置无效。");
        }

        if (!StorageLocationResolver.TryProbeDirectoryWritable(mirrorDir, createIfMissing: true, out string? writeError))
        {
            throw new IOException($"外部镜像备份目录当前不可写或未连接（{mirrorDir}）：{writeError}");
        }

        StorageLocationResolver.EnsureSafetyNoticeFiles(string.Empty, mirrorDir);

        int copied = 0;
        int skipped = 0;
        int failed = 0;
        var warnings = new List<string>();
        HashSet<string> pinned = LoadPinnedSet(backupDir);

        if (Directory.Exists(backupDir))
        {
            FileInfo[] localBackups = new DirectoryInfo(backupDir)
                .GetFiles("fintally_*.db")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToArray();

            foreach (FileInfo file in localBackups)
            {
                ct.ThrowIfCancellationRequested();
                string targetMirrorPath = Path.Combine(mirrorDir, file.Name);
                if (File.Exists(targetMirrorPath))
                {
                    var existing = new FileInfo(targetMirrorPath);
                    if (existing.Length == file.Length)
                    {
                        skipped++;
                        continue;
                    }
                }

                (bool ok, _, string? warning) = await TryCopyVerifiedFileToMirrorAsync(file.FullName, mirrorDir, file.Name, ct);
                if (ok)
                {
                    copied++;
                }
                else
                {
                    failed++;
                    warnings.Add($"{file.Name}: {warning}");
                }
            }
        }

        try
        {
            SavePinnedSet(mirrorDir, pinned);
        }
        catch (Exception ex)
        {
            warnings.Add($"同步锁定清单失败：{ex.Message}");
        }

        return new MirrorSyncResult(
            MirrorDirectory: mirrorDir,
            CopiedCount: copied,
            SkippedExistingCount: skipped,
            FailedCount: failed,
            Warnings: warnings);
    }

    public async Task RestoreFromBackupAsync(string backupFilePath, CancellationToken ct = default)
    {
        string fullBackupPath = Path.GetFullPath(backupFilePath);
        if (!File.Exists(fullBackupPath))
        {
            throw new FileNotFoundException("指定的备份文件不存在。", fullBackupPath);
        }

        string dbPath = _connectionFactory.DatabasePath;
        if (string.Equals(fullBackupPath, Path.GetFullPath(dbPath), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("禁止将当前正在使用的活动数据库作为备份源恢复到自身。");
        }

        // 1. 先校验目标备份完整性与 FinTally 库结构/架构版本，防止用空文件、无关库或未来版本库覆盖主库
        await VerifyIntegrityAsync(fullBackupPath, ct);
        await VerifyFinTallySchemaAndVersionAsync(fullBackupPath, ct);

        string dbDir = Path.GetDirectoryName(dbPath) ?? AppContext.BaseDirectory;
        Directory.CreateDirectory(dbDir);

        // 2. 先将待恢复文件拷贝到独立暂存文件，彻底免疫 PruneOldBackups 清理
        //    注意：File.Copy 会继承源备份的 ReadOnly 属性，必须立即剥离只读位，否则恢复后主库无法写入或启用 WAL！
        string stagingPath = Path.Combine(dbDir, $"fintally_restore_stage_{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(fullBackupPath, stagingPath, overwrite: true);
            ClearReadOnlyAttribute(stagingPath);
            await VerifyIntegrityAsync(stagingPath, ct);

            // 3. 对当前在线主库创建保护性快照（同时把原备份路径加入豁免保护）并尽量截断刷盘 WAL
            if (File.Exists(dbPath))
            {
                await CreateOnlineBackupInternalAsync("PreRestoreSafety", protectedFilePath: fullBackupPath, ct);
                try
                {
                    await using SqliteConnection ckptConn = await _connectionFactory.OpenConnectionAsync(ct);
                    await using SqliteCommand ckptCmd = ckptConn.CreateCommand();
                    ckptCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    await ckptCmd.ExecuteNonQueryAsync(ct);
                }
                catch
                {
                    // 若存在未决读事务则忽略检查点失败，继续以安全快照兜底
                }
            }

            // 4. 释放连接池，原子替换主库后清理残留 WAL/SHM 附属文件
            SqliteConnection.ClearAllPools();
            ClearReadOnlyAttribute(dbPath);
            MoveFileWithRetry(stagingPath, dbPath);
            ClearReadOnlyAttribute(dbPath);
            await DeleteFileWithRetryAsync(dbPath + "-wal", ct);
            await DeleteFileWithRetryAsync(dbPath + "-shm", ct);

            // 5. 校验恢复后的主库完整性并确保 WAL 模式生效
            await VerifyIntegrityAsync(dbPath, ct);
            await using (SqliteConnection verifyConn = await _connectionFactory.OpenConnectionAsync(ct))
            {
                await using SqliteCommand walCmd = verifyConn.CreateCommand();
                walCmd.CommandText = "PRAGMA journal_mode = WAL;";
                await walCmd.ExecuteNonQueryAsync(ct);
            }

            // 6. 自动补跑增量 Schema 迁移（确保恢复旧版历史备份后自动升级至当前版本）
            await new SqliteDatabaseInitializer(_connectionFactory).InitializeAsync(ct);
        }
        finally
        {
            if (File.Exists(stagingPath))
            {
                try
                {
                    ClearReadOnlyAttribute(stagingPath);
                    File.Delete(stagingPath);
                }
                catch
                {
                    // 忽略临时文件清理失败
                }
            }
        }
    }

    private static async Task VerifyFinTallySchemaAndVersionAsync(string dbFilePath, CancellationToken ct)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbFilePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };

        await using var conn = new SqliteConnection(builder.ToString());
        await conn.OpenAsync(ct);

        int userVersion;
        await using (SqliteCommand verCmd = conn.CreateCommand())
        {
            verCmd.CommandText = "PRAGMA user_version;";
            userVersion = Convert.ToInt32(await verCmd.ExecuteScalarAsync(ct));
        }

        if (userVersion < 1 || userVersion > SqliteDatabaseInitializer.CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"备份文件架构版本（v{userVersion}）不受当前程序支持（支持范围：v1 ~ v{SqliteDatabaseInitializer.CurrentSchemaVersion}）。");
        }

        await using SqliteCommand tblCmd = conn.CreateCommand();
        tblCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('app_settings', 'suppliers', 'purchase_items');";
        long requiredCount = Convert.ToInt64(await tblCmd.ExecuteScalarAsync(ct));
        if (requiredCount < 3)
        {
            throw new InvalidOperationException("所选文件不是有效的 FinTally 账套数据库（缺少核心数据表）。");
        }
    }

    private async Task VacuumIntoFileAsync(string targetPath, CancellationToken ct)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "VACUUM INTO @targetPath;";
        cmd.Parameters.AddWithValue("@targetPath", targetPath);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private string GetBackupDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_options.BackupDirectory))
        {
            return Path.GetFullPath(_options.BackupDirectory);
        }

        string dbDir = Path.GetDirectoryName(_connectionFactory.DatabasePath) ?? AppContext.BaseDirectory;
        return Path.Combine(dbDir, "backups");
    }

    private bool TryGetValidMirrorDirectory(string localBackupDir, out string? mirrorDir, out string? warning)
    {
        mirrorDir = null;
        warning = null;

        if (string.IsNullOrWhiteSpace(_options.MirrorBackupDirectory))
        {
            return false;
        }

        string raw = _options.MirrorBackupDirectory.Trim();
        if (!Path.IsPathRooted(raw))
        {
            warning = $"外部镜像备份目录必须是完整绝对路径：{raw}";
            return false;
        }

        string normalizedMirror;
        try
        {
            normalizedMirror = StorageLocationResolver.NormalizeDirectoryPath(raw);
        }
        catch (Exception ex)
        {
            warning = $"外部镜像备份目录格式无效：{ex.Message}";
            return false;
        }

        if (StorageLocationResolver.IsSameOrNestedPath(normalizedMirror, localBackupDir))
        {
            warning = "外部镜像备份目录不能与本地热备份目录相同或存在嵌套关系。";
            return false;
        }

        string? dbDir = Path.GetDirectoryName(_connectionFactory.DatabasePath);
        if (!string.IsNullOrWhiteSpace(dbDir) && StorageLocationResolver.IsSameOrNestedPath(normalizedMirror, dbDir))
        {
            warning = "外部镜像备份目录不能位于主数据库目录内。";
            return false;
        }

        mirrorDir = normalizedMirror;
        return true;
    }

    private async Task<(bool Succeeded, string? MirrorFilePath, string? Warning)> TryMirrorSingleBackupAsync(
        string sourceBackupPath,
        string mirrorDir,
        string fileName,
        HashSet<string> pinned,
        CancellationToken ct)
    {
        try
        {
            string? driveRoot = Path.GetPathRoot(mirrorDir);
            if (string.IsNullOrWhiteSpace(driveRoot) || !Directory.Exists(driveRoot))
            {
                return (false, null, $"镜像盘未就绪（{mirrorDir}），本次仅保留本地热备份。");
            }

            Directory.CreateDirectory(mirrorDir);
            StorageLocationResolver.EnsureSafetyNoticeFiles(string.Empty, mirrorDir);

            (bool ok, string? targetPath, string? warning) =
                await TryCopyVerifiedFileToMirrorAsync(sourceBackupPath, mirrorDir, fileName, ct);

            if (!ok)
            {
                return (false, null, warning);
            }

            try
            {
                SavePinnedSet(mirrorDir, pinned);
                PruneOldBackups(mirrorDir, protectedFilePath: targetPath, pinned);
            }
            catch
            {
                // 镜像轮转或清单同步失败不视为备份失败
            }

            return (true, targetPath, null);
        }
        catch (Exception ex)
        {
            return (false, null, $"镜像目录写入失败（{mirrorDir}）：{ex.Message}");
        }
    }

    private async Task<(bool Succeeded, string? TargetPath, string? Warning)> TryCopyVerifiedFileToMirrorAsync(
        string sourceFilePath,
        string mirrorDir,
        string fileName,
        CancellationToken ct)
    {
        string targetPath = Path.Combine(mirrorDir, fileName);
        string stagingPath = Path.Combine(mirrorDir, $".fintally_mirror_{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(sourceFilePath, stagingPath, overwrite: true);
            ClearReadOnlyAttribute(stagingPath);
            await VerifyIntegrityAsync(stagingPath, ct);

            ClearReadOnlyAttribute(targetPath);
            File.Move(stagingPath, targetPath, overwrite: true);

            if (_options.ProtectBackupFilesReadOnly)
            {
                TryApplyReadOnlyAttribute(targetPath);
            }

            return (true, targetPath, null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
        finally
        {
            if (File.Exists(stagingPath))
            {
                try
                {
                    ClearReadOnlyAttribute(stagingPath);
                    File.Delete(stagingPath);
                }
                catch
                {
                    // 忽略临时文件清理失败
                }
            }
        }
    }

    private void PruneOldBackups(string backupDir, string? protectedFilePath, HashSet<string> pinned)
    {
        int retention = Math.Max(1, _options.MaxBackupRetentionCount);
        string? protectedNorm = string.IsNullOrWhiteSpace(protectedFilePath)
            ? null
            : Path.GetFullPath(protectedFilePath);

        if (!Directory.Exists(backupDir))
        {
            return;
        }

        var candidates = new DirectoryInfo(backupDir)
            .GetFiles("fintally_*.db")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ToList();

        int kept = 0;
        foreach (FileInfo file in candidates)
        {
            bool isProtected = protectedNorm is not null
                && string.Equals(file.FullName, protectedNorm, StringComparison.OrdinalIgnoreCase);
            bool isPinned = pinned.Contains(file.Name);

            // 受保护文件与用户星标锁定文件永久豁免自动淘汰，且不挤占常规留存配额
            if (isProtected || isPinned)
            {
                continue;
            }

            if (kept < retention)
            {
                kept++;
                continue;
            }

            try
            {
                ClearReadOnlyAttribute(file.FullName);
                file.Delete();
            }
            catch
            {
                // 忽略单次文件占用清理失败，留待下次清理
            }
        }
    }

    private static HashSet<string> LoadPinnedSet(string backupDir)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string manifestPath = Path.Combine(backupDir, PinnedManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return result;
        }

        try
        {
            string json = File.ReadAllText(manifestPath, Encoding.UTF8);
            List<string>? items = JsonSerializer.Deserialize<List<string>>(json, JsonOptions);
            if (items is not null)
            {
                foreach (string item in items)
                {
                    if (!string.IsNullOrWhiteSpace(item))
                    {
                        result.Add(Path.GetFileName(item.Trim()));
                    }
                }
            }
        }
        catch
        {
            // 清单损坏时安全降级为空集合，避免阻断备份与列表加载
        }

        return result;
    }

    private static void SavePinnedSet(string backupDir, HashSet<string> pinned)
    {
        Directory.CreateDirectory(backupDir);
        string manifestPath = Path.Combine(backupDir, PinnedManifestFileName);
        List<string> ordered = pinned.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        string json = JsonSerializer.Serialize(ordered, JsonOptions);

        string tempPath = manifestPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            ClearReadOnlyAttribute(manifestPath);
            File.Move(tempPath, manifestPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static bool TryApplyReadOnlyAttribute(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return false;
            FileAttributes attrs = File.GetAttributes(filePath);
            File.SetAttributes(filePath, attrs | FileAttributes.ReadOnly);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ClearReadOnlyAttribute(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return;
            FileAttributes attrs = File.GetAttributes(filePath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch
        {
            // 忽略属性清理失败，由后续 IO 操作抛出真实异常
        }
    }

    private static async Task DeleteFileWithRetryAsync(string path, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (!File.Exists(path)) return;
            try
            {
                ClearReadOnlyAttribute(path);
                File.Delete(path);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                SqliteConnection.ClearAllPools();
                await Task.Delay(80, ct);
            }
        }
    }

    private static void MoveFileWithRetry(string sourcePath, string destPath)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                ClearReadOnlyAttribute(destPath);
                File.Move(sourcePath, destPath, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                SqliteConnection.ClearAllPools();
                Thread.Sleep(80);
            }
        }
    }

    private static async Task VerifyIntegrityAsync(string dbFilePath, CancellationToken ct)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbFilePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };

        await using var conn = new SqliteConnection(csb.ToString());
        await conn.OpenAsync(ct);

        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check;";
        string? result = (await cmd.ExecuteScalarAsync(ct))?.ToString();

        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"SQLite 完整性校验失败（{dbFilePath}）：{result}");
        }
    }
}
