using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Infrastructure.Excel;
using FinTally.Infrastructure.Persistence;
using FinTally.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace FinTally.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddFinTallyInfrastructure(
        this IServiceCollection services,
        DatabaseOptions options,
        StorageLocationInfo? storageLocation = null)
    {
        string dbFullPath = Path.GetFullPath(options.DatabasePath);
        string dbDir = Path.GetDirectoryName(dbFullPath) ?? AppContext.BaseDirectory;
        string defaultDataRoot = string.Equals(Path.GetFileName(dbDir), "data", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(dbDir) ?? dbDir
            : dbDir;
        string backupDir = string.IsNullOrWhiteSpace(options.BackupDirectory)
            ? Path.Combine(defaultDataRoot, "backups")
            : Path.GetFullPath(options.BackupDirectory);

        StorageLocationInfo resolvedLocation = storageLocation ?? new StorageLocationInfo(
            DataRootDirectory: defaultDataRoot,
            DatabasePath: dbFullPath,
            BackupDirectory: backupDir,
            LogDirectory: Path.Combine(defaultDataRoot, "logs"),
            Mode: StorageLocationMode.DefaultLocalAppData,
            IsOnSystemDrive: StorageLocationResolver.IsOnSameDrive(defaultDataRoot, StorageLocationResolver.GetSystemDriveRoot()),
            RecommendedNonSystemRoot: null,
            RecommendedRootHasExistingDatabase: false,
            BootstrapConfigFilePath: Path.Combine(defaultDataRoot, StorageLocationResolver.BootstrapConfigFileName));

        services.AddSingleton(options);
        services.AddSingleton(resolvedLocation);
        services.AddSingleton<SqliteConnectionFactory>();
        services.AddSingleton<ISqliteConnectionFactory>(sp => sp.GetRequiredService<SqliteConnectionFactory>());
        services.AddSingleton<IUnitOfWork>(sp => sp.GetRequiredService<SqliteConnectionFactory>());
        services.AddSingleton<IDatabaseInitializer, SqliteDatabaseInitializer>();
        services.AddSingleton<IBackupService, SqliteBackupService>();
        services.AddSingleton<IStorageLocationService>(sp =>
            new StorageLocationService(
                sp.GetRequiredService<StorageLocationInfo>(),
                sp.GetRequiredService<IBackupService>()));

        services.AddSingleton<ISupplierRepository, SupplierRepository>();
        services.AddSingleton<IMaterialRepository, MaterialRepository>();
        services.AddSingleton<IImportBatchRepository, ImportBatchRepository>();
        services.AddSingleton<IPurchaseRepository, PurchaseRepository>();
        services.AddSingleton<IReconciliationRepository, ReconciliationRepository>();
        services.AddSingleton<IAuditLogRepository, AuditLogRepository>();
        services.AddSingleton<ISettingsRepository, SettingsRepository>();
        services.AddSingleton<ISystemMaintenanceRepository, SystemMaintenanceRepository>();

        services.AddSingleton<IThirdPartyPurchaseParser, ThirdPartyVoucherBlockParser>();
        services.AddSingleton<IMaterialMasterParser, MaterialMasterParser>();
        services.AddSingleton<IFormatAExcelCodec, FormatABlockCodec>();
        services.AddSingleton<IExcelTemplateGenerator, ExcelTemplateGenerator>();
        services.AddSingleton<IAccountingFlatExporter, AccountingFlatExcelExporter>();
        services.AddSingleton<IReconciliationReportExporter, ReconciliationReportExporter>();
        services.AddSingleton<AuxiliaryExcelService>();
        services.AddSingleton<IImportIssuesExporter>(sp => sp.GetRequiredService<AuxiliaryExcelService>());
        services.AddSingleton<IDeliveryWeightBatchParser>(sp => sp.GetRequiredService<AuxiliaryExcelService>());

        return services;
    }
}
