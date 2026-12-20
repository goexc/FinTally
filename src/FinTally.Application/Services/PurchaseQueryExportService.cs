using FinTally.Application.Abstractions;
using FinTally.Application.Models;

namespace FinTally.Application.Services;

public sealed class PurchaseQueryExportService
{
    private readonly IPurchaseRepository _purchaseRepository;
    private readonly IFormatAExcelCodec _formatACodec;
    private readonly IExcelTemplateGenerator _templateGenerator;
    private readonly IAuditLogRepository _auditLogRepository;

    public PurchaseQueryExportService(
        IPurchaseRepository purchaseRepository,
        IFormatAExcelCodec formatACodec,
        IExcelTemplateGenerator templateGenerator,
        IAuditLogRepository auditLogRepository)
    {
        _purchaseRepository = purchaseRepository;
        _formatACodec = formatACodec;
        _templateGenerator = templateGenerator;
        _auditLogRepository = auditLogRepository;
    }

    public Task<IReadOnlyList<PurchaseDetailView>> QueryDetailsAsync(
        PurchaseQueryFilter filter,
        CancellationToken ct = default) =>
        _purchaseRepository.QueryDetailsAsync(filter, ct);

    public Task<PurchaseTotalsSummary> QueryTotalsAsync(
        PurchaseQueryFilter filter,
        CancellationToken ct = default) =>
        _purchaseRepository.QueryTotalsAsync(filter, ct);

    public async Task<(int VoucherCount, int ItemCount)> ExportFormatAAsync(
        string outputPath,
        PurchaseQueryFilter filter,
        CancellationToken ct = default)
    {
        IReadOnlyList<FormatAVoucherBlock> vouchers =
            await _purchaseRepository.QueryVouchersForFormatAAsync(filter, ct);

        if (vouchers.Count == 0)
        {
            throw new InvalidOperationException("当前筛选条件下没有可导出的采购明细记录。");
        }

        await _formatACodec.ExportAsync(outputPath, vouchers, ct);

        int itemCount = vouchers.Sum(v => v.Items.Count);
        await _auditLogRepository.AppendAsync(
            "EXPORT_FORMAT_A",
            Path.GetFileName(outputPath),
            $"按格式 A 导出采购开单 {vouchers.Count} 张（共 {itemCount} 行明细）至 {Path.GetFileName(outputPath)}",
            ct);

        return (vouchers.Count, itemCount);
    }

    public Task ExportMaterialTemplateAsync(string outputPath, CancellationToken ct = default) =>
        _templateGenerator.GenerateMaterialTemplateAsync(outputPath, ct);

    public Task ExportPurchaseSampleTemplateAsync(string outputPath, CancellationToken ct = default) =>
        _templateGenerator.GeneratePurchaseSampleTemplateAsync(outputPath, ct);
}
