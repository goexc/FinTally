using System.Text;
using System.Text.Json;
using FinTally.Application.Models;

namespace FinTally.Infrastructure.Persistence;

/// <summary>
/// 账套数据根目录解析器：支持默认用户目录、非系统盘自定义目录（storage-config.json）与显式便携模式（portable.mode），
/// 并内置系统受保护目录拦截、可写性探测、非系统盘推荐与防误删警示文件生成。
/// </summary>
public static class StorageLocationResolver
{
    public const string BootstrapConfigFileName = "storage-config.json";
    public const string PortableModeMarkerFileName = "portable.mode";
    public const string SafetyNoticeFileName = "_请勿手动删除_FinTally财务账套数据.txt";
    public const string DefaultPortableFolderName = "FinTallyData";
    public const string DefaultNonSystemFolderName = "FinTallyData";

    private const long MinRecommendedDriveTotalBytes = 2L * 1024 * 1024 * 1024; // 跳过 < 2GB 的 OEM 恢复分区
    private const long MinRecommendedDriveFreeBytes = 256L * 1024 * 1024;       // 至少 256MB 可用空间

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private sealed class StorageBootstrapConfig
    {
        public string? DataRootPath { get; set; }
        public bool InitialSetupCompleted { get; set; }
        public string? UpdatedAt { get; set; }
    }

    public static StorageLocationInfo Resolve(
        string? appBaseDirectory = null,
        string? localAppDataDirectory = null)
    {
        string appBase = string.IsNullOrWhiteSpace(appBaseDirectory)
            ? AppContext.BaseDirectory
            : appBaseDirectory;
        string localAppData = string.IsNullOrWhiteSpace(localAppDataDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataDirectory;

        string systemDriveRoot = GetSystemDriveRoot();
        IReadOnlyList<string> protectedRoots = GetProtectedSystemRoots();
        IReadOnlyList<string> candidateNonSystemDrives = DiscoverCandidateNonSystemDriveRoots(systemDriveRoot);

        return ResolveCore(
            appBase,
            localAppData,
            systemDriveRoot,
            protectedRoots,
            candidateNonSystemDrives);
    }

    internal static StorageLocationInfo ResolveCore(
        string appBaseDirectory,
        string localAppDataDirectory,
        string systemDriveRoot,
        IReadOnlyList<string> protectedSystemRoots,
        IReadOnlyList<string> candidateNonSystemDriveRoots)
    {
        string normalizedAppBase = NormalizeDirectoryPath(appBaseDirectory);
        string defaultLocalRoot = NormalizeDirectoryPath(Path.Combine(localAppDataDirectory, "FinTally"));
        string bootstrapConfigPath = Path.Combine(defaultLocalRoot, BootstrapConfigFileName);

        (string? recommendedRoot, bool recommendedHasDb) = ResolveRecommendedNonSystemRoot(candidateNonSystemDriveRoots);

        string? bootstrapNotice = null;
        bool configuredUnavailable = false;
        string? unavailableConfiguredRoot = null;

        // 1. 优先检查显式便携模式标记文件（portable.mode）
        string portableMarkerPath = Path.Combine(normalizedAppBase, PortableModeMarkerFileName);
        if (File.Exists(portableMarkerPath))
        {
            string portableRoot = ResolvePortableRootPath(normalizedAppBase, portableMarkerPath);
            if (IsInsideAnyDirectory(portableRoot, protectedSystemRoots))
            {
                bootstrapNotice = $"检测到便携模式标记文件，但目标目录位于系统受保护路径（{portableRoot}），已自动回退到安全数据目录。";
            }
            else if (TryProbeDirectoryWritable(portableRoot, createIfMissing: true, out string? portableError))
            {
                return BuildLocationInfo(
                    portableRoot,
                    StorageLocationMode.PortableDirectory,
                    systemDriveRoot,
                    recommendedRoot,
                    recommendedHasDb,
                    bootstrapConfigPath);
            }
            else
            {
                bootstrapNotice = $"检测到便携模式标记文件，但目标目录不可写（{portableRoot}：{portableError}），已自动回退到安全数据目录。";
            }
        }

        // 2. 检查用户级引导配置（%LocalAppData%\FinTally\storage-config.json）
        StorageBootstrapConfig? config = TryLoadBootstrapConfig(bootstrapConfigPath);
        if (config is not null && !string.IsNullOrWhiteSpace(config.DataRootPath))
        {
            string? customRoot = TryNormalizeFullPath(config.DataRootPath);
            if (string.IsNullOrWhiteSpace(customRoot))
            {
                configuredUnavailable = true;
                unavailableConfiguredRoot = config.DataRootPath.Trim();
                bootstrapNotice = $"已配置的自定义数据目录格式无效（{unavailableConfiguredRoot}），已临时回退至默认目录。";
            }
            else if (string.Equals(customRoot, defaultLocalRoot, StringComparison.OrdinalIgnoreCase))
            {
                return BuildLocationInfo(
                    defaultLocalRoot,
                    StorageLocationMode.DefaultLocalAppData,
                    systemDriveRoot,
                    recommendedRoot,
                    recommendedHasDb,
                    bootstrapConfigPath,
                    bootstrapNotice);
            }
            else if (IsInsideAnyDirectory(customRoot, protectedSystemRoots))
            {
                configuredUnavailable = true;
                unavailableConfiguredRoot = customRoot;
                bootstrapNotice = $"已配置的自定义数据目录位于系统受保护路径（{customRoot}），已安全回退至默认目录。";
            }
            else if (TryProbeDirectoryWritable(customRoot, createIfMissing: true, out string? customError))
            {
                return BuildLocationInfo(
                    customRoot,
                    StorageLocationMode.CustomDirectory,
                    systemDriveRoot,
                    recommendedRoot,
                    recommendedHasDb,
                    bootstrapConfigPath,
                    bootstrapNotice);
            }
            else
            {
                configuredUnavailable = true;
                unavailableConfiguredRoot = customRoot;
                bootstrapNotice = $"自定义数据目录当前无法访问（{customRoot}：{customError}），已临时回退至默认目录。请确认对应磁盘已连接。";
            }
        }

        // 3. 默认回退至 %LocalAppData%\FinTally
        return BuildLocationInfo(
            defaultLocalRoot,
            StorageLocationMode.DefaultLocalAppData,
            systemDriveRoot,
            recommendedRoot,
            recommendedHasDb,
            bootstrapConfigPath,
            bootstrapNotice,
            configuredUnavailable,
            unavailableConfiguredRoot);
    }

    public static bool ShouldPromptInitialStorageSetup(StorageLocationInfo location)
    {
        if (location.Mode != StorageLocationMode.DefaultLocalAppData)
        {
            return false;
        }

        if (location.ConfiguredCustomRootUnavailable)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(location.RecommendedNonSystemRoot))
        {
            return false;
        }

        // 如果已经有引导配置，或默认目录下已有历史账套库，则不打断启动（改由界面温和横幅引导）
        if (File.Exists(location.BootstrapConfigFilePath) || File.Exists(location.DatabasePath))
        {
            return false;
        }

        return true;
    }

    public static void SaveBootstrapConfig(
        string bootstrapConfigFilePath,
        string? customDataRootPath,
        bool initialSetupCompleted = true)
    {
        string fullConfigPath = Path.GetFullPath(bootstrapConfigFilePath);
        string? configDir = Path.GetDirectoryName(fullConfigPath);
        if (!string.IsNullOrWhiteSpace(configDir))
        {
            Directory.CreateDirectory(configDir);
        }

        var payload = new StorageBootstrapConfig
        {
            DataRootPath = string.IsNullOrWhiteSpace(customDataRootPath)
                ? null
                : NormalizeDirectoryPath(customDataRootPath),
            InitialSetupCompleted = initialSetupCompleted,
            UpdatedAt = SqliteEnumMapper.NowIso()
        };

        string json = JsonSerializer.Serialize(payload, JsonOptions);
        string tempPath = fullConfigPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, fullConfigPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    public static void EnsureSafetyNoticeFiles(string dataRootDirectory, string? mirrorDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(dataRootDirectory))
        {
            string normalizedRoot = NormalizeDirectoryPath(dataRootDirectory);
            string dataDir = Path.Combine(normalizedRoot, "data");
            string backupDir = Path.Combine(normalizedRoot, "backups");

            string rootNotice = $"""
                ====================================================================
                FinTally 财务核算与供应商对账系统 · 核心财务账套数据目录
                ====================================================================

                【重要提醒：请勿手动删除、重命名或随意移动本目录及内部文件！】

                目录结构说明：
                - data\fintally.db         : 核心 SQLite 财务账套数据库（含 -wal/-shm 事务日志）
                - backups\fintally_*.db    : 自动与手动生成的在线热备份快照（默认带只读保护）
                - backups\backup_locks.json: 已星标锁定的重要备份清单（免受自动轮转清理）
                - logs\                    : 系统运行日志

                安全操作建议：
                1. 如需迁移账套目录、配置异地/云盘镜像备份或恢复历史备份，请在 FinTally
                   软件内进入【设置与备份】页面操作。
                2. 重装系统（仅格式化 C 盘）后，只要本目录位于非系统盘，重新安装 FinTally
                   后在【设置与备份】中选择「挂载已有账套」指向本目录即可完整恢复全部历史账套。
                ====================================================================
                """;

            string dataNotice = """
                【FinTally 核心数据库目录 — 请勿手动删除或修改】
                本目录存放 FinTally 财务主库（fintally.db）及 SQLite WAL 事务日志（-wal/-shm）。
                删除任一文件均可能导致财务数据丢失。如需备份或恢复，请直接在 FinTally 软件内操作。
                """;

            string backupNotice = """
                【FinTally 本地热备份目录 — 请勿手动删除】
                本目录存放经 SQLite 完整性校验的热备份快照（默认启用只读属性防误改）。
                在 FinTally【设置与备份】中可锁定重要月结备份、一键恢复历史快照或同步至外部镜像目录。
                """;

            TryWriteNoticeIfMissing(normalizedRoot, rootNotice);
            TryWriteNoticeIfMissing(dataDir, dataNotice);
            TryWriteNoticeIfMissing(backupDir, backupNotice);
        }

        if (!string.IsNullOrWhiteSpace(mirrorDirectory))
        {
            string mirrorNotice = """
                【FinTally 外部镜像备份目录 — 请勿手动删除】
                本目录用于存放 FinTally 自动/手动同步的第二份异地热备份副本（默认只读保护），
                用于在电脑重装系统、硬盘损坏或主目录误删时兜底恢复全部财务账套数据。
                """;
            TryWriteNoticeIfMissing(mirrorDirectory, mirrorNotice);
        }
    }

    public static string GetSystemDriveRoot()
    {
        try
        {
            string? root = Path.GetPathRoot(Environment.SystemDirectory);
            if (!string.IsNullOrWhiteSpace(root))
            {
                return EnsureTrailingSeparator(Path.GetFullPath(root));
            }
        }
        catch
        {
            // 忽略异常并回退默认 C:\
        }

        return @"C:\";
    }

    public static IReadOnlyList<string> GetProtectedSystemRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddSpecialFolder(Environment.SpecialFolder folder)
        {
            string path = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(path))
            {
                roots.Add(NormalizeDirectoryPath(path));
            }
        }

        AddSpecialFolder(Environment.SpecialFolder.ProgramFiles);
        AddSpecialFolder(Environment.SpecialFolder.ProgramFilesX86);
        AddSpecialFolder(Environment.SpecialFolder.Windows);
        AddSpecialFolder(Environment.SpecialFolder.System);
        AddSpecialFolder(Environment.SpecialFolder.SystemX86);

        return roots.ToList();
    }

    public static bool IsOnSameDrive(string path, string driveRoot)
    {
        try
        {
            string? pathRoot = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(pathRoot)) return false;
            return string.Equals(
                EnsureTrailingSeparator(pathRoot),
                EnsureTrailingSeparator(driveRoot),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsInsideAnyDirectory(string candidatePath, IReadOnlyList<string> parentDirectories)
    {
        string normalizedCandidate = EnsureTrailingSeparator(NormalizeDirectoryPath(candidatePath));
        foreach (string parent in parentDirectories)
        {
            if (string.IsNullOrWhiteSpace(parent)) continue;
            string normalizedParent = EnsureTrailingSeparator(NormalizeDirectoryPath(parent));
            if (normalizedCandidate.StartsWith(normalizedParent, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsSameOrNestedPath(string pathA, string pathB)
    {
        string normA = EnsureTrailingSeparator(NormalizeDirectoryPath(pathA));
        string normB = EnsureTrailingSeparator(NormalizeDirectoryPath(pathB));
        return normA.StartsWith(normB, StringComparison.OrdinalIgnoreCase)
            || normB.StartsWith(normA, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsDriveRootPath(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrWhiteSpace(root)) return false;
        return string.Equals(
            EnsureTrailingSeparator(full),
            EnsureTrailingSeparator(root),
            StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeDirectoryPath(string path)
    {
        string full = Path.GetFullPath(path.Trim());
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrWhiteSpace(root)
            && string.Equals(EnsureTrailingSeparator(full), EnsureTrailingSeparator(root), StringComparison.OrdinalIgnoreCase))
        {
            return EnsureTrailingSeparator(root);
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static bool TryProbeDirectoryWritable(string directoryPath, bool createIfMissing, out string? errorMessage)
    {
        errorMessage = null;
        try
        {
            string normalized = NormalizeDirectoryPath(directoryPath);
            string? root = Path.GetPathRoot(normalized);
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                errorMessage = $"目标磁盘根目录不存在或未就绪（{root ?? normalized}）";
                return false;
            }

            string probeDir;
            if (createIfMissing)
            {
                Directory.CreateDirectory(normalized);
                probeDir = normalized;
            }
            else
            {
                // 仅检查时不创建目标目录，沿父级找到最近已存在目录做写入探测
                string? existingAncestor = normalized;
                while (!string.IsNullOrEmpty(existingAncestor) && !Directory.Exists(existingAncestor))
                {
                    existingAncestor = Path.GetDirectoryName(existingAncestor);
                }

                if (string.IsNullOrEmpty(existingAncestor) || !Directory.Exists(existingAncestor))
                {
                    errorMessage = "找不到可访问的父级目录";
                    return false;
                }

                probeDir = existingAncestor;
            }

            string probeFile = Path.Combine(probeDir, $".fintally_write_probe_{Guid.NewGuid():N}.tmp");
            try
            {
                using FileStream fs = new(probeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                fs.WriteByte(0x46);
            }
            finally
            {
                if (File.Exists(probeFile))
                {
                    try { File.Delete(probeFile); } catch { }
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    private static IReadOnlyList<string> DiscoverCandidateNonSystemDriveRoots(string systemDriveRoot)
    {
        var candidates = new List<string>();
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    {
                        continue;
                    }

                    string root = EnsureTrailingSeparator(drive.RootDirectory.FullName);
                    if (string.Equals(root, EnsureTrailingSeparator(systemDriveRoot), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (drive.TotalSize < MinRecommendedDriveTotalBytes
                        || drive.AvailableFreeSpace < MinRecommendedDriveFreeBytes)
                    {
                        continue;
                    }

                    candidates.Add(root);
                }
                catch
                {
                    // 跳过只读/加密未解锁/异常卷
                }
            }
        }
        catch
        {
            // 忽略卷枚举异常
        }

        return candidates
            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static (string? RecommendedRoot, bool HasExistingDatabase) ResolveRecommendedNonSystemRoot(
        IReadOnlyList<string> candidateNonSystemDriveRoots)
    {
        if (candidateNonSystemDriveRoots.Count == 0)
        {
            return (null, false);
        }

        // 优先发现非系统盘中已存在的 FinTallyData\data\fintally.db（便于重装系统后自动找回旧账套）
        foreach (string driveRoot in candidateNonSystemDriveRoots)
        {
            string candidate = NormalizeDirectoryPath(Path.Combine(driveRoot, DefaultNonSystemFolderName));
            if (File.Exists(Path.Combine(candidate, "data", "fintally.db")))
            {
                return (candidate, true);
            }
        }

        string firstCandidate = NormalizeDirectoryPath(Path.Combine(candidateNonSystemDriveRoots[0], DefaultNonSystemFolderName));
        return (firstCandidate, false);
    }

    private static string ResolvePortableRootPath(string appBaseDir, string portableMarkerPath)
    {
        try
        {
            foreach (string rawLine in File.ReadLines(portableMarkerPath))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith(';'))
                {
                    continue;
                }

                string combined = Path.IsPathRooted(line)
                    ? line
                    : Path.Combine(appBaseDir, line);
                return NormalizeDirectoryPath(combined);
            }
        }
        catch
        {
            // 标记文件不可读时退回默认子目录名
        }

        return NormalizeDirectoryPath(Path.Combine(appBaseDir, DefaultPortableFolderName));
    }

    private static StorageBootstrapConfig? TryLoadBootstrapConfig(string configPath)
    {
        if (!File.Exists(configPath))
        {
            return null;
        }

        try
        {
            string json = File.ReadAllText(configPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<StorageBootstrapConfig>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryNormalizeFullPath(string rawPath)
    {
        try
        {
            string trimmed = rawPath.Trim();
            if (!Path.IsPathRooted(trimmed))
            {
                return null;
            }

            return NormalizeDirectoryPath(trimmed);
        }
        catch
        {
            return null;
        }
    }

    private static StorageLocationInfo BuildLocationInfo(
        string dataRoot,
        StorageLocationMode mode,
        string systemDriveRoot,
        string? recommendedNonSystemRoot,
        bool recommendedHasExistingDb,
        string bootstrapConfigPath,
        string? bootstrapNotice = null,
        bool configuredUnavailable = false,
        string? unavailableConfiguredRoot = null)
    {
        string normalizedRoot = NormalizeDirectoryPath(dataRoot);
        string dataDir = Path.Combine(normalizedRoot, "data");
        string backupDir = Path.Combine(normalizedRoot, "backups");
        string logDir = Path.Combine(normalizedRoot, "logs");

        return new StorageLocationInfo(
            DataRootDirectory: normalizedRoot,
            DatabasePath: Path.Combine(dataDir, "fintally.db"),
            BackupDirectory: backupDir,
            LogDirectory: logDir,
            Mode: mode,
            IsOnSystemDrive: IsOnSameDrive(normalizedRoot, systemDriveRoot),
            RecommendedNonSystemRoot: recommendedNonSystemRoot,
            RecommendedRootHasExistingDatabase: recommendedHasExistingDb,
            BootstrapConfigFilePath: bootstrapConfigPath,
            BootstrapNotice: bootstrapNotice,
            ConfiguredCustomRootUnavailable: configuredUnavailable,
            UnavailableConfiguredRoot: unavailableConfiguredRoot);
    }

    private static void TryWriteNoticeIfMissing(string directoryPath, string content)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
            {
                return;
            }

            string noticePath = Path.Combine(directoryPath, SafetyNoticeFileName);
            if (!File.Exists(noticePath))
            {
                File.WriteAllText(noticePath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            }
        }
        catch
        {
            // 提示文件写入失败不影响主流程
        }
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
}
