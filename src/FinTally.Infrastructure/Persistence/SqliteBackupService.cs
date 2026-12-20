using System.Text.RegularExpressions;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using Microsoft.Data.Sqlite;

namespace FinTally.Infrastructure.Persistence;

/// <summary>
/// 基于 SQLite VACUUM INTO 的在线热备份与安全恢复服务。
/// 修复 P0-3：恢复历史备份时保护目标备份免被 PruneOldBackups 误删，并通过暂存文件原子替换主库。
/// </summary>
public sealed partial class SqliteBackupService : IBackupService
{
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

        await using (SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct))
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "VACUUM INTO @targetPath;";
            cmd.Parameters.AddWithValue("@targetPath", targetPath);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await VerifyIntegrityAsync(targetPath, ct);
        PruneOldBackups(backupDir, protectedFilePath);

        var fileInfo = new FileInfo(targetPath);
        return new BackupInfo(
            FilePath: targetPath,
            FileName: fileInfo.Name,
            SizeBytes: fileInfo.Length,
            CreatedAtLocal: fileInfo.CreationTime,
            Reason: safeReason);
    }

    public IReadOnlyList<BackupInfo> ListBackups()
    {
        string backupDir = GetBackupDirectory();
        if (!Directory.Exists(backupDir))
        {
            return [];
        }

        return new DirectoryInfo(backupDir)
            .GetFiles("fintally_*.db")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f =>
            {
                string stem = Path.GetFileNameWithoutExtension(f.Name);
                string[] parts = stem.Split('_', 5);
                string reason = parts.Length >= 5 ? parts[4] : "Backup";
                return new BackupInfo(f.FullName, f.Name, f.Length, f.LastWriteTime, reason);
            })
            .ToList();
    }

    public async Task RestoreFromBackupAsync(string backupFilePath, CancellationToken ct = default)
    {
        string fullBackupPath = Path.GetFullPath(backupFilePath);
        if (!File.Exists(fullBackupPath))
        {
            throw new FileNotFoundException("指定的备份文件不存在。", fullBackupPath);
        }

        // 1. 先校验目标备份完整性，防止用损坏文件覆盖主库
        await VerifyIntegrityAsync(fullBackupPath, ct);

        string dbPath = _connectionFactory.DatabasePath;
        string dbDir = Path.GetDirectoryName(dbPath) ?? AppContext.BaseDirectory;
        Directory.CreateDirectory(dbDir);

        // 2. 先将待恢复文件拷贝到独立暂存文件，彻底免疫 PruneOldBackups 清理
        string stagingPath = Path.Combine(dbDir, $"fintally_restore_stage_{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(fullBackupPath, stagingPath, overwrite: true);
            await VerifyIntegrityAsync(stagingPath, ct);

            // 3. 对当前在线主库创建保护性快照（同时把原备份路径加入豁免保护）
            if (File.Exists(dbPath))
            {
                await CreateOnlineBackupInternalAsync("PreRestoreSafety", protectedFilePath: fullBackupPath, ct);
            }

            // 4. 释放连接池并带重试清理 WAL/SHM 附属文件，最后原子移动替换主库
            SqliteConnection.ClearAllPools();
            await DeleteFileWithRetryAsync(dbPath + "-wal", ct);
            await DeleteFileWithRetryAsync(dbPath + "-shm", ct);

            MoveFileWithRetry(stagingPath, dbPath);

            // 5. 校验恢复后的主库完整性并确保 WAL 模式生效
            await VerifyIntegrityAsync(dbPath, ct);
            await using SqliteConnection verifyConn = await _connectionFactory.OpenConnectionAsync(ct);
            await using SqliteCommand walCmd = verifyConn.CreateCommand();
            walCmd.CommandText = "PRAGMA journal_mode = WAL;";
            await walCmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            if (File.Exists(stagingPath))
            {
                try { File.Delete(stagingPath); } catch { }
            }
        }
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

    private void PruneOldBackups(string backupDir, string? protectedFilePath)
    {
        int retention = Math.Max(1, _options.MaxBackupRetentionCount);
        string? protectedNorm = string.IsNullOrWhiteSpace(protectedFilePath)
            ? null
            : Path.GetFullPath(protectedFilePath);

        var candidates = new DirectoryInfo(backupDir)
            .GetFiles("fintally_*.db")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ToList();

        int kept = 0;
        foreach (FileInfo file in candidates)
        {
            bool isProtected = protectedNorm is not null
                && string.Equals(file.FullName, protectedNorm, StringComparison.OrdinalIgnoreCase);

            if (isProtected || kept < retention)
            {
                if (!isProtected) kept++;
                continue;
            }

            try
            {
                file.Delete();
            }
            catch
            {
                // 忽略单次文件占用清理失败，留待下次清理
            }
        }
    }

    private static async Task DeleteFileWithRetryAsync(string path, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (!File.Exists(path)) return;
            try
            {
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
