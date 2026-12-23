using FinTally.Application.Models;
using FinTally.Domain.Engines;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;

namespace FinTally.Application.Abstractions;

public interface IDatabaseInitializer
{
    Task InitializeAsync(CancellationToken ct = default);
}

public interface IUnitOfWork
{
    Task ExecuteInTransactionAsync(Func<CancellationToken, Task> action, CancellationToken ct = default);
    Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct = default);
}

public interface IBackupService
{
    Task<BackupInfo> CreateOnlineBackupAsync(string reason, CancellationToken ct = default);
    IReadOnlyList<BackupInfo> ListBackups();
    Task RestoreFromBackupAsync(string backupFilePath, CancellationToken ct = default);
    bool SetBackupPinned(string backupFileName, bool isPinned);
    Task<BackupInfo> ExportBackupSnapshotAsync(string destinationFilePath, CancellationToken ct = default);
    Task<MirrorSyncResult> SyncBackupsToMirrorAsync(CancellationToken ct = default);
}

public interface IStorageLocationService
{
    StorageLocationInfo CurrentLocation { get; }
    Task<TargetDirectoryInspectionResult> InspectTargetDirectoryAsync(string targetDataRoot, CancellationToken ct = default);
    Task<DataRootSwitchResult> SwitchOrMigrateDataRootAsync(
        string targetDataRoot,
        DataRootSwitchMode switchMode,
        CancellationToken ct = default);
    void EnsureSafetyNoticeFiles(string dataRootDirectory, string? mirrorDirectory = null);
}

public interface ISupplierRepository
{
    Task<Supplier?> FindByNameOrAliasAsync(string nameOrAlias, CancellationToken ct = default);
    Task<Supplier> GetOrCreateByCanonicalNameAsync(string canonicalName, string? supplierCode = null, CancellationToken ct = default);
    Task AddAliasAsync(long supplierId, string aliasName, CancellationToken ct = default);
    Task RemoveAliasAsync(long supplierId, string aliasName, CancellationToken ct = default);
    Task MergeSuppliersAsync(long sourceSupplierId, long targetSupplierId, CancellationToken ct = default);
    Task<IReadOnlyList<SupplierWithAliases>> GetAllWithAliasesAsync(CancellationToken ct = default);
}

public interface IMaterialRepository
{
    Task<Material?> FindBySpecCodeAsync(string specCode, CancellationToken ct = default);
    Task<Material> GetOrCreateAsync(string specCode, string materialName, string unit = "件", CancellationToken ct = default);
    Task<int> InsertPriceRulesBatchAsync(IReadOnlyList<MaterialPriceRule> rules, CancellationToken ct = default);
    Task<int> UpdatePendingRulePricesBatchAsync(
        IReadOnlyList<(long RuleId, decimal UnitPrice, decimal TaxRate, decimal DrawingWeight, string? PriceRemark)> updates,
        CancellationToken ct = default);
    Task<bool> UpdatePriceRuleAsync(MaterialPriceRuleUpdateRequest request, CancellationToken ct = default);
    Task<bool> SetPriceRuleVoidedAsync(long ruleId, bool isVoided, CancellationToken ct = default);
    Task<bool> DeletePriceRuleAsync(long ruleId, CancellationToken ct = default);
    Task<bool> CanRevertMaterialBatchAsync(long batchId, CancellationToken ct = default);
    Task<int> RevertMaterialBatchAsync(long batchId, CancellationToken ct = default);
    Task<IReadOnlyList<MaterialPriceRule>> GetActivePriceRulesAsync(long? supplierId = null, CancellationToken ct = default);
    Task<IReadOnlyList<MaterialPriceRuleView>> QueryPriceRuleViewsAsync(
        long? supplierId = null,
        string? keyword = null,
        bool includeVoided = false,
        CancellationToken ct = default);
    Task<MaterialPriceRuleView?> GetPriceRuleViewByIdAsync(long ruleId, CancellationToken ct = default);
    Task<IReadOnlyList<MaterialPriceRuleView>> QueryPriceRuleViewsBySupplierAndMaterialAsync(
        long supplierId,
        long materialId,
        bool includeVoided = false,
        CancellationToken ct = default);
    Task<int> InvalidateCalculationsByPriceRuleAsync(long priceRuleId, CancellationToken ct = default);
    Task<IReadOnlyList<MaterialPriceRuleView>> QueryPriceRuleViewsByMaterialAsync(
        long materialId,
        bool includeVoided = true,
        CancellationToken ct = default);
    Task<IReadOnlyList<MaterialCatalogItem>> ListMaterialCatalogAsync(CancellationToken ct = default);
    Task<MaterialCatalogItem?> GetMaterialCatalogItemAsync(long materialId, CancellationToken ct = default);
}

public interface IImportBatchRepository
{
    Task<ImportBatch?> FindActiveBySha256Async(BatchType batchType, string fileSha256, CancellationToken ct = default);
    Task<long> CreateAsync(ImportBatch batch, CancellationToken ct = default);
    Task<IReadOnlyList<ImportBatch>> GetRecentAsync(int limit = 50, CancellationToken ct = default);
    Task MarkRevertedAsync(long batchId, string remark, CancellationToken ct = default);
}

public interface IPurchaseRepository
{
    Task<IReadOnlyDictionary<string, ExistingPurchaseSnapshot>> GetExistingSnapshotsByKeysAsync(
        IReadOnlyCollection<string> businessKeys,
        CancellationToken ct = default);

    Task<(int VoucherCount, int InsertedItems)> BulkInsertVouchersAndItemsAsync(
        IReadOnlyList<(PurchaseVoucher Voucher, IReadOnlyList<PurchaseItem> Items)> vouchersWithItems,
        CancellationToken ct = default);

    Task<int> ApplyConflictOverwritesAsync(
        IReadOnlyList<(long ItemId, PurchaseItem UpdatedItem)> overwrites,
        CancellationToken ct = default);

    Task<int> SaveCalculationsBatchAsync(
        IReadOnlyList<(long ItemId, CalcStatus Status, PurchaseCalculation? Calculation)> updates,
        CancellationToken ct = default);

    Task<IReadOnlyList<PurchaseDetailView>> QueryDetailsAsync(
        PurchaseQueryFilter filter,
        CancellationToken ct = default);

    Task<IReadOnlyList<FormatAVoucherBlock>> QueryVouchersForFormatAAsync(
        PurchaseQueryFilter filter,
        CancellationToken ct = default);

    Task<IReadOnlyList<PurchaseCalculationCandidate>> QueryCalculationCandidatesAsync(
        AccountingRunFilter filter,
        CancellationToken ct = default);

    Task<PurchaseCalculationCandidate?> GetCalculationCandidateByIdAsync(
        long itemId,
        CancellationToken ct = default);

    Task<bool> UpdateItemDeliveryWeightAsync(
        long itemId,
        decimal deliveryWeight,
        CancellationToken ct = default);

    Task<int> BatchUpdateDeliveryWeightsByKeyAsync(
        IReadOnlyList<(string BusinessKey, decimal DeliveryWeight)> patches,
        CancellationToken ct = default);

    Task<bool> UpdateVoucherInvoiceNoAsync(
        long voucherId,
        string? invoiceNo,
        CancellationToken ct = default);

    Task<PurchaseTotalsSummary> QueryTotalsAsync(
        PurchaseQueryFilter filter,
        CancellationToken ct = default);

    Task<bool> CanRevertBatchAsync(long batchId, CancellationToken ct = default);
    Task<int> RevertBatchItemsAsync(long batchId, CancellationToken ct = default);
    Task<DashboardSummary> GetDashboardSummaryAsync(BackupInfo? latestBackup, CancellationToken ct = default);

    Task<IReadOnlyList<ReconcileInternalRow>> QueryInternalRowsForReconcileAsync(
        long supplierId,
        DateOnly dateFrom,
        DateOnly dateTo,
        bool filterByRefYearMonth = false,
        CancellationToken ct = default);

    Task<IReadOnlyList<MaterialSettlementHistoryItem>> QuerySettlementHistoryByMaterialAsync(
        long materialId,
        CancellationToken ct = default);
}

public interface IReconciliationRepository
{
    Task<long> SaveSessionAsync(
        ReconciliationSession session,
        IReadOnlyList<ReconciliationItem> items,
        CancellationToken ct = default);

    Task<(int LockedItems, int InvoicesWrittenBack)> ConfirmAndLockSessionAsync(
        long sessionId,
        IReadOnlyList<(long PurchaseItemId, ReconcileStatus Status, bool ShouldLock)> itemUpdates,
        IReadOnlyDictionary<string, string> docNoToInvoiceNo,
        CancellationToken ct = default,
        long? expectedSupplierId = null);

    Task<int> UnconfirmAndUnlockSessionAsync(long sessionId, CancellationToken ct = default);

    Task<IReadOnlyList<ReconciliationSessionSummaryView>> GetRecentSessionsAsync(
        int limit = 50,
        CancellationToken ct = default);

    Task<IReadOnlyList<ReconciliationItemHistoryView>> GetSessionItemsAsync(
        long sessionId,
        CancellationToken ct = default);

    Task<bool> UpdateResolutionNoteAsync(
        long reconciliationItemId,
        string? note,
        CancellationToken ct = default);
}

public interface IAuditLogRepository
{
    Task AppendAsync(string actionType, string? targetRef, string summary, CancellationToken ct = default);
    Task<IReadOnlyList<AuditLog>> GetRecentAsync(int limit = 100, CancellationToken ct = default);
}

public interface ISettingsRepository
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task SetAsync(string key, string value, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default);
}

public interface ISystemMaintenanceRepository
{
    Task<SystemDataStatistics> GetDataStatisticsAsync(CancellationToken ct = default);
    Task ClearAllBusinessDataAsync(string auditTargetRef, string auditSummary, CancellationToken ct = default);
}
