using FinTally.Application.Models;
using FinTally.Infrastructure.Persistence;
using FinTally.Infrastructure.Persistence.Repositories;
using Microsoft.Data.Sqlite;

namespace FinTally.Integration.Tests;

public sealed class StorageAndBackupProtectionIntegrationTests : IDisposable
{
    private readonly string _tempRoot;

    public StorageAndBackupProtectionIntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "FinTallyStorageProtect_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                ClearReadOnlyRecursively(_tempRoot);
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // 忽略临时目录清理占用
            }
        }
    }

    private static void ClearReadOnlyRecursively(string directoryPath)
    {
        foreach (string file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                }
            }
            catch
            {
                // 忽略单文件属性清理失败
            }
        }
    }

    private string CreateSubDir(string name)
    {
        string path = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void ResolveCore_PortableMode_WorksInWritableAppDir_AndFallsBackInProtectedProgramFiles()
    {
        string localAppData = CreateSubDir("LocalAppData");
        string writableAppDir = CreateSubDir("PortableApp");
        File.WriteAllText(Path.Combine(writableAppDir, StorageLocationResolver.PortableModeMarkerFileName), "");

        string fakeProgramFiles = CreateSubDir("FakeProgramFiles");
        string protectedAppDir = Path.Combine(fakeProgramFiles, "FinTally");
        Directory.CreateDirectory(protectedAppDir);
        File.WriteAllText(Path.Combine(protectedAppDir, StorageLocationResolver.PortableModeMarkerFileName), "");

        StorageLocationInfo portableResult = StorageLocationResolver.ResolveCore(
            appBaseDirectory: writableAppDir,
            localAppDataDirectory: localAppData,
            systemDriveRoot: @"C:\",
            protectedSystemRoots: [fakeProgramFiles],
            candidateNonSystemDriveRoots: []);

        Assert.Equal(StorageLocationMode.PortableDirectory, portableResult.Mode);
        Assert.Equal(Path.Combine(writableAppDir, StorageLocationResolver.DefaultPortableFolderName), portableResult.DataRootDirectory);
        Assert.Null(portableResult.BootstrapNotice);

        StorageLocationInfo fallbackResult = StorageLocationResolver.ResolveCore(
            appBaseDirectory: protectedAppDir,
            localAppDataDirectory: localAppData,
            systemDriveRoot: @"C:\",
            protectedSystemRoots: [fakeProgramFiles],
            candidateNonSystemDriveRoots: []);

        Assert.Equal(StorageLocationMode.DefaultLocalAppData, fallbackResult.Mode);
        Assert.Equal(Path.Combine(localAppData, "FinTally"), fallbackResult.DataRootDirectory);
        Assert.Contains("系统受保护路径", fallbackResult.BootstrapNotice);
    }

    [Fact]
    public void ResolveCore_CustomConfig_ResolvesAndDetectsReinstallDiscoveryAndInitialPromptRules()
    {
        string localAppData = CreateSubDir("LocalAppData2");
        string appDir = CreateSubDir("AppBin");
        string fakeDriveD = CreateSubDir("FakeDriveD");
        string fakeDriveE = CreateSubDir("FakeDriveE");

        // 模拟重装系统后：E:\FinTallyData 下已存在历史账套库
        string existingLedgerDir = Path.Combine(fakeDriveE, StorageLocationResolver.DefaultNonSystemFolderName, "data");
        Directory.CreateDirectory(existingLedgerDir);
        File.WriteAllBytes(Path.Combine(existingLedgerDir, "fintally.db"), [1, 2, 3]);

        StorageLocationInfo initial = StorageLocationResolver.ResolveCore(
            appBaseDirectory: appDir,
            localAppDataDirectory: localAppData,
            systemDriveRoot: @"C:\",
            protectedSystemRoots: [],
            candidateNonSystemDriveRoots: [fakeDriveD, fakeDriveE]);

        Assert.Equal(StorageLocationMode.DefaultLocalAppData, initial.Mode);
        Assert.Equal(Path.Combine(fakeDriveE, StorageLocationResolver.DefaultNonSystemFolderName), initial.RecommendedNonSystemRoot);
        Assert.True(initial.RecommendedRootHasExistingDatabase);
        Assert.True(StorageLocationResolver.ShouldPromptInitialStorageSetup(initial));

        // 模拟已有老版本 LocalAppData 库时，不打断启动弹窗
        Directory.CreateDirectory(Path.GetDirectoryName(initial.DatabasePath)!);
        File.WriteAllBytes(initial.DatabasePath, [9, 9]);
        Assert.False(StorageLocationResolver.ShouldPromptInitialStorageSetup(initial));

        // 保存自定义配置指向 D:\CustomFinTallyData 后，下次解析直连自定义目录
        string customRoot = Path.Combine(fakeDriveD, "CustomFinTallyData");
        StorageLocationResolver.SaveBootstrapConfig(initial.BootstrapConfigFilePath, customRoot, initialSetupCompleted: true);

        StorageLocationInfo customResolved = StorageLocationResolver.ResolveCore(
            appBaseDirectory: appDir,
            localAppDataDirectory: localAppData,
            systemDriveRoot: @"C:\",
            protectedSystemRoots: [],
            candidateNonSystemDriveRoots: [fakeDriveD, fakeDriveE]);

        Assert.Equal(StorageLocationMode.CustomDirectory, customResolved.Mode);
        Assert.Equal(customRoot, customResolved.DataRootDirectory);
        Assert.False(customResolved.ConfiguredCustomRootUnavailable);

        // 若自定义路径指向不可创建的阻塞路径（例如父路径被同名文件占用或盘符离线），应标记 ConfiguredCustomRootUnavailable 并安全回退
        string blockingFile = Path.Combine(_tempRoot, "offline_drive_blocker.dat");
        File.WriteAllText(blockingFile, "blocker");
        string unavailablePath = Path.Combine(blockingFile, "FinTallyData");
        StorageLocationResolver.SaveBootstrapConfig(initial.BootstrapConfigFilePath, unavailablePath, initialSetupCompleted: true);
        StorageLocationInfo offlineResolved = StorageLocationResolver.ResolveCore(
            appBaseDirectory: appDir,
            localAppDataDirectory: localAppData,
            systemDriveRoot: @"C:\",
            protectedSystemRoots: [],
            candidateNonSystemDriveRoots: []);

        Assert.Equal(StorageLocationMode.DefaultLocalAppData, offlineResolved.Mode);
        Assert.True(offlineResolved.ConfiguredCustomRootUnavailable);
        Assert.Equal(unavailablePath, offlineResolved.UnavailableConfiguredRoot);
    }

    [Fact]
    public async Task BackupProtection_ReadOnlyPinningMirrorSyncAndRestore_WorkEndToEnd()
    {
        string dataRoot = CreateSubDir("LedgerPrimary");
        string dbPath = Path.Combine(dataRoot, "data", "fintally.db");
        string backupDir = Path.Combine(dataRoot, "backups");
        string mirrorDir = CreateSubDir("ExternalMirror");

        var options = new DatabaseOptions
        {
            DatabasePath = dbPath,
            BackupDirectory = backupDir,
            MirrorBackupDirectory = mirrorDir,
            MaxBackupRetentionCount = 2,
            ProtectBackupFilesReadOnly = true
        };

        var factory = new SqliteConnectionFactory(options);
        var initializer = new SqliteDatabaseInitializer(factory);
        await initializer.InitializeAsync();

        var supplierRepo = new SupplierRepository(factory);
        var backupService = new SqliteBackupService(factory, options);

        await supplierRepo.GetOrCreateByCanonicalNameAsync("月结锁定基准供应商");
        BackupInfo pinnedSnap = await backupService.CreateOnlineBackupAsync("MonthClose");

        // 1. 验证本地备份与镜像备份均已生成且带只读保护
        Assert.True(File.Exists(pinnedSnap.FilePath));
        Assert.True(new FileInfo(pinnedSnap.FilePath).IsReadOnly);
        Assert.True(pinnedSnap.IsReadOnly);
        Assert.True(pinnedSnap.MirroredSuccessfully);
        Assert.NotNull(pinnedSnap.MirrorFilePath);
        Assert.True(File.Exists(pinnedSnap.MirrorFilePath));
        Assert.True(new FileInfo(pinnedSnap.MirrorFilePath!).IsReadOnly);
        Assert.True(File.Exists(Path.Combine(mirrorDir, StorageLocationResolver.SafetyNoticeFileName)));

        // 2. 星标锁定第一份备份，随后再创建 3 份新备份（超过 MaxBackupRetentionCount = 2）
        Assert.True(backupService.SetBackupPinned(pinnedSnap.FileName, true));

        await supplierRepo.GetOrCreateByCanonicalNameAsync("普通批次供应商A");
        await Task.Delay(25);
        BackupInfo snap2 = await backupService.CreateOnlineBackupAsync("Snap2");

        await supplierRepo.GetOrCreateByCanonicalNameAsync("普通批次供应商B");
        await Task.Delay(25);
        BackupInfo snap3 = await backupService.CreateOnlineBackupAsync("Snap3");

        await supplierRepo.GetOrCreateByCanonicalNameAsync("待回滚丢弃供应商C");
        await Task.Delay(25);
        BackupInfo snap4 = await backupService.CreateOnlineBackupAsync("Snap4");

        // 验证：星标锁定的 pinnedSnap 永久保留，只读的过期非锁定 snap2 被自动剥离只读并淘汰，共留存 1 锁定 + 2 常规 = 3 份
        IReadOnlyList<BackupInfo> list = backupService.ListBackups();
        Assert.Equal(3, list.Count);
        Assert.Contains(list, b => b.FileName == pinnedSnap.FileName && b.IsPinned);
        Assert.DoesNotContain(list, b => b.FileName == snap2.FileName);
        Assert.Contains(list, b => b.FileName == snap3.FileName);
        Assert.Contains(list, b => b.FileName == snap4.FileName);

        // 3. 验证从只读备份恢复后，主库必须恢复为可写状态且数据回滚正确
        await backupService.RestoreFromBackupAsync(pinnedSnap.FilePath);
        Assert.False(new FileInfo(dbPath).IsReadOnly);
        Assert.NotNull(await supplierRepo.FindByNameOrAliasAsync("月结锁定基准供应商"));
        Assert.Null(await supplierRepo.FindByNameOrAliasAsync("待回滚丢弃供应商C"));

        // 确认恢复后主库可继续正常写入
        await supplierRepo.GetOrCreateByCanonicalNameAsync("恢复后新写入供应商");
        Assert.NotNull(await supplierRepo.FindByNameOrAliasAsync("恢复后新写入供应商"));

        // 4. 验证镜像目录不可写/离线时（父路径不可创建）本地热备份仍可成功且返回友好告警
        string mirrorBlockerFile = Path.Combine(_tempRoot, "offline_mirror_blocker.dat");
        File.WriteAllText(mirrorBlockerFile, "blocker");
        options.MirrorBackupDirectory = Path.Combine(mirrorBlockerFile, "FinTallyMirror");
        BackupInfo offlineMirrorSnap = await backupService.CreateOnlineBackupAsync("OfflineMirrorTest");
        Assert.True(File.Exists(offlineMirrorSnap.FilePath));
        Assert.False(offlineMirrorSnap.MirroredSuccessfully);
        Assert.False(string.IsNullOrWhiteSpace(offlineMirrorSnap.MirrorWarning));

        // 5. 验证手动全量同步至新镜像目录与独立快照导出
        string newMirrorDir = CreateSubDir("SecondMirror");
        options.MirrorBackupDirectory = newMirrorDir;
        MirrorSyncResult sync1 = await backupService.SyncBackupsToMirrorAsync();
        Assert.True(sync1.CopiedCount >= 2);
        Assert.Equal(0, sync1.FailedCount);

        MirrorSyncResult sync2 = await backupService.SyncBackupsToMirrorAsync();
        Assert.Equal(0, sync2.CopiedCount);
        Assert.Equal(sync1.CopiedCount, sync2.SkippedExistingCount);

        string exportedPath = Path.Combine(_tempRoot, "Exports", "fintally_manual_export.db");
        BackupInfo exported = await backupService.ExportBackupSnapshotAsync(exportedPath);
        Assert.True(File.Exists(exported.FilePath));
        Assert.False(new FileInfo(exported.FilePath).IsReadOnly);
    }

    [Fact]
    public async Task StorageLocationService_MigratesConsistently_BlocksOverwrite_AndAttachesExistingLedger()
    {
        string bootstrapConfigPath = Path.Combine(_tempRoot, "LocalBootstrap", StorageLocationResolver.BootstrapConfigFileName);
        string sourceRoot = CreateSubDir("SourceLedger");
        string protectedRoot = CreateSubDir("FakeProgramFilesRoot");
        string targetRoot = Path.Combine(_tempRoot, "MigratedLedger");

        var dbOptions = new DatabaseOptions
        {
            DatabasePath = Path.Combine(sourceRoot, "data", "fintally.db"),
            BackupDirectory = Path.Combine(sourceRoot, "backups"),
            MaxBackupRetentionCount = 5,
            ProtectBackupFilesReadOnly = true
        };

        var factory = new SqliteConnectionFactory(dbOptions);
        var initializer = new SqliteDatabaseInitializer(factory);
        await initializer.InitializeAsync();

        var supplierRepo = new SupplierRepository(factory);
        var backupService = new SqliteBackupService(factory, dbOptions);

        await supplierRepo.GetOrCreateByCanonicalNameAsync("迁移验证供应商");
        BackupInfo snap = await backupService.CreateOnlineBackupAsync("BeforeMigrate");
        backupService.SetBackupPinned(snap.FileName, true);

        var sourceLocation = new StorageLocationInfo(
            DataRootDirectory: sourceRoot,
            DatabasePath: dbOptions.DatabasePath,
            BackupDirectory: dbOptions.BackupDirectory,
            LogDirectory: Path.Combine(sourceRoot, "logs"),
            Mode: StorageLocationMode.DefaultLocalAppData,
            IsOnSystemDrive: true,
            RecommendedNonSystemRoot: targetRoot,
            RecommendedRootHasExistingDatabase: false,
            BootstrapConfigFilePath: bootstrapConfigPath);

        var storageService = new StorageLocationService(
            sourceLocation,
            backupService,
            protectedSystemRoots: [protectedRoot],
            systemDriveRoot: @"C:\");

        // 1. 拦截受保护系统目录与父子重叠目录
        TargetDirectoryInspectionResult protectedCheck =
            await storageService.InspectTargetDirectoryAsync(Path.Combine(protectedRoot, "FinTallyData"));
        Assert.False(protectedCheck.IsValid);

        TargetDirectoryInspectionResult nestedCheck =
            await storageService.InspectTargetDirectoryAsync(Path.Combine(sourceRoot, "sub"));
        Assert.False(nestedCheck.IsValid);

        // 2. 执行在线一致性迁移至新目录
        DataRootSwitchResult migrated = await storageService.SwitchOrMigrateDataRootAsync(
            targetRoot,
            DataRootSwitchMode.MigrateCurrentLedger);

        Assert.True(migrated.RestartRequired);
        Assert.Equal(1, migrated.CopiedBackupCount);
        Assert.True(File.Exists(Path.Combine(targetRoot, "data", "fintally.db")));
        Assert.False(new FileInfo(Path.Combine(targetRoot, "data", "fintally.db")).IsReadOnly);
        Assert.True(File.Exists(Path.Combine(targetRoot, "backups", snap.FileName)));
        Assert.True(File.Exists(Path.Combine(targetRoot, "backups", SqliteBackupService.PinnedManifestFileName)));
        Assert.True(File.Exists(Path.Combine(targetRoot, StorageLocationResolver.SafetyNoticeFileName)));
        Assert.True(File.Exists(bootstrapConfigPath));
        // 原目录文件应完整保留作为兜底
        Assert.True(File.Exists(dbOptions.DatabasePath));

        // 校验迁移后的新库能独立打开且包含完整业务数据
        var migratedFactory = new SqliteConnectionFactory(new DatabaseOptions
        {
            DatabasePath = migrated.TargetDatabasePath,
            BackupDirectory = Path.Combine(targetRoot, "backups")
        });
        var migratedSupplierRepo = new SupplierRepository(migratedFactory);
        Assert.NotNull(await migratedSupplierRepo.FindByNameOrAliasAsync("迁移验证供应商"));

        // 3. 再次尝试迁移到已有账套的目标目录必须被阻止覆盖
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storageService.SwitchOrMigrateDataRootAsync(targetRoot, DataRootSwitchMode.MigrateCurrentLedger));

        // 4. 挂载已有账套（即使用户误选了内层 data 目录也能自动规整并校验通过）
        TargetDirectoryInspectionResult attachInspect =
            await storageService.InspectTargetDirectoryAsync(Path.Combine(targetRoot, "data"));
        Assert.True(attachInspect.IsValid);
        Assert.Equal(targetRoot, attachInspect.NormalizedDataRoot);
        Assert.True(attachInspect.HasExistingDatabase);
        Assert.True(attachInspect.ExistingDatabaseValid);

        DataRootSwitchResult attached = await storageService.SwitchOrMigrateDataRootAsync(
            Path.Combine(targetRoot, "data"),
            DataRootSwitchMode.AttachExistingLedger);
        Assert.Equal(targetRoot, attached.TargetDataRoot);

        // 5. 拒绝挂载损坏的伪造 .db 文件
        string corruptRoot = CreateSubDir("CorruptLedger");
        Directory.CreateDirectory(Path.Combine(corruptRoot, "data"));
        File.WriteAllText(Path.Combine(corruptRoot, "data", "fintally.db"), "not a sqlite database");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storageService.SwitchOrMigrateDataRootAsync(corruptRoot, DataRootSwitchMode.AttachExistingLedger));

        // 6. 便携模式下应明确禁止通过界面写入 bootstrap 配置切换目录
        var portableLocation = sourceLocation with { Mode = StorageLocationMode.PortableDirectory };
        var portableService = new StorageLocationService(portableLocation, backupService, [protectedRoot], @"C:\");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            portableService.SwitchOrMigrateDataRootAsync(CreateSubDir("AnotherTarget"), DataRootSwitchMode.MigrateCurrentLedger));
    }
}
