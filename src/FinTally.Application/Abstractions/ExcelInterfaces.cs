using FinTally.Application.Models;

namespace FinTally.Application.Abstractions;

public interface IThirdPartyPurchaseParser
{
    Task<ParsedPurchaseWorkbook> ParseAsync(string filePath, CancellationToken ct = default);
}

public interface IMaterialMasterParser
{
    Task<ParsedMaterialWorkbook> ParseAsync(string filePath, CancellationToken ct = default);
}

public interface IFormatAExcelCodec
{
    Task ExportAsync(string outputPath, IReadOnlyList<FormatAVoucherBlock> vouchers, CancellationToken ct = default);
    Task<ParsedFormatAWorkbook> ParseAsync(string filePath, CancellationToken ct = default);
}

public interface IExcelTemplateGenerator
{
    Task GenerateMaterialTemplateAsync(string outputPath, CancellationToken ct = default);
    Task GeneratePurchaseSampleTemplateAsync(string outputPath, CancellationToken ct = default);
}

public interface IAccountingFlatExporter
{
    Task ExportAsync(
        string outputPath,
        IReadOnlyList<PurchaseDetailView> details,
        PurchaseTotalsSummary totals,
        CancellationToken ct = default);
}

public interface IReconciliationReportExporter
{
    Task Export4SheetReportAsync(
        string outputPath,
        ReconciliationRunOutcome outcome,
        CancellationToken ct = default);
}

public interface IImportIssuesExporter
{
    Task ExportPurchaseIssuesAsync(
        string outputPath,
        PurchaseImportPreview preview,
        CancellationToken ct = default);

    Task ExportMaterialIssuesAsync(
        string outputPath,
        MaterialImportPreview preview,
        CancellationToken ct = default);
}

public sealed record ParsedWeightPatchRow(
    int SourceRowNo,
    string BusinessKey,
    decimal DeliveryWeight);

public interface IDeliveryWeightBatchParser
{
    Task<(IReadOnlyList<ParsedWeightPatchRow> Rows, IReadOnlyList<string> Warnings)> ParseAsync(
        string filePath,
        CancellationToken ct = default);
}
